using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Podish.Core;

// Version 5 frame: signed 64-bit raw length, signed 64-bit compressed length,
// SHA-256 of raw bytes, followed by exactly one Brotli stream. All lengths are
// little-endian. No intermediate uncompressed copy is made.
internal static class CompressedCheckpointPayload
{
    internal static void Write(Stream destination, Action<Stream> write, long maxFileBytes, long maxRawBytes)
    {
        if (!destination.CanSeek) throw new ArgumentException("Checkpoint output must be seekable.");
        var header = destination.Position;
        destination.Write(new byte[48]);
        long start = destination.Position;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long raw;
        using (var limitedOutput = new LimitedWriteStream(destination, maxFileBytes))
        using (var compressed = new BrotliStream(limitedOutput, CompressionLevel.Fastest, leaveOpen: true))
        using (var counted = new HashingWriteStream(compressed, hash, maxRawBytes))
        {
            write(counted);
            raw = counted.Count;
        }
        long end = destination.Position;
        if (raw <= 0 || end > maxFileBytes || end <= start) throw new InvalidDataException("Invalid compressed checkpoint size.");
        destination.Position = header;
        using (var writer = new BinaryWriter(destination, System.Text.Encoding.UTF8, leaveOpen: true))
        { writer.Write(raw); writer.Write(end - start); writer.Write(hash.GetHashAndReset()); }
        destination.Position = end;
    }

    internal static Reader Open(Stream source, long maxFileBytes, long maxRawBytes)
    {
        if (!source.CanSeek || source.Length > maxFileBytes) throw new InvalidDataException("Invalid compressed checkpoint source.");
        using var reader = new BinaryReader(source, System.Text.Encoding.UTF8, leaveOpen: true);
        long raw = reader.ReadInt64(), compressed = reader.ReadInt64();
        byte[] digest = reader.ReadBytes(32);
        if (raw <= 0 || raw > maxRawBytes || compressed <= 0 || digest.Length != 32 ||
            compressed != source.Length - source.Position)
            throw new InvalidDataException("Invalid compressed checkpoint frame length.");
        return new Reader(source, raw, compressed, digest);
    }

    private sealed class LimitedWriteStream(Stream inner, long limit) : Stream
    {
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> bytes)
        { if (bytes.Length > limit - inner.Position) throw new InvalidDataException("Checkpoint file exceeds the size limit."); inner.Write(bytes); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class HashingWriteStream(Stream inner, IncrementalHash hash, long maximum) : Stream
    {
        internal long Count { get; private set; }
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > maximum - Count) throw new InvalidDataException("Checkpoint uncompressed payload exceeds the size limit.");
            hash.AppendData(bytes); Count += bytes.Length; inner.Write(bytes);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    internal sealed class Reader : Stream
    {
        private readonly Stream _source;
        private readonly long _expectedRaw;
        private readonly byte[] _digest;
        private readonly byte[] _input = new byte[65536];
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private BrotliDecoder _decoder = new();
        private long _compressedRemaining, _raw;
        private int _start, _end;
        private bool _done;
        internal Reader(Stream source, long raw, long compressed, byte[] digest)
        { _source = source; _expectedRaw = raw; _compressedRemaining = compressed; _digest = digest; }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> destination)
        {
            if (_done || destination.IsEmpty) return 0;
            while (true)
            {
                if (_start == _end && _compressedRemaining > 0)
                {
                    int wanted = (int)Math.Min(_input.Length, _compressedRemaining);
                    _end = _source.Read(_input, 0, wanted); _start = 0;
                    if (_end == 0) throw new InvalidDataException("Truncated compressed checkpoint.");
                    _compressedRemaining -= _end;
                }
                var status = _decoder.Decompress(_input.AsSpan(_start, _end - _start), destination, out int consumed, out int written);
                _start += consumed;
                if (written > _expectedRaw - _raw) throw new InvalidDataException("Compressed checkpoint exceeds its declared length.");
                _hash.AppendData(destination[..written]); _raw += written;
                if (status == OperationStatus.InvalidData) throw new InvalidDataException("Malformed compressed checkpoint.");
                if (status == OperationStatus.Done)
                {
                    if (_compressedRemaining != 0 || _start != _end || _raw != _expectedRaw ||
                        !CryptographicOperations.FixedTimeEquals(_hash.GetHashAndReset(), _digest))
                        throw new InvalidDataException("Compressed checkpoint length, digest or trailing data is invalid.");
                    _done = true;
                }
                else if (status == OperationStatus.NeedMoreData)
                {
                    if (_compressedRemaining == 0) throw new InvalidDataException("Truncated compressed checkpoint.");
                    int retained = _end - _start;
                    if (retained != 0) _input.AsSpan(_start, retained).CopyTo(_input);
                    _start = 0; _end = retained;
                    int wanted = (int)Math.Min(_input.Length - retained, _compressedRemaining);
                    if (wanted == 0) throw new InvalidDataException("Invalid compressed checkpoint decoder state.");
                    int read = _source.Read(_input, retained, wanted);
                    if (read == 0) throw new InvalidDataException("Truncated compressed checkpoint.");
                    _end += read; _compressedRemaining -= read;
                }
                if (written != 0) return written;
                if (_done) return 0;
                if (consumed == 0 && status != OperationStatus.NeedMoreData)
                    throw new InvalidDataException("Compressed checkpoint decoder made no progress.");
            }
        }
        internal void Complete()
        { Span<byte> buffer = stackalloc byte[4096]; while (Read(buffer) != 0) { } if (!_done) throw new InvalidDataException("Incomplete compressed checkpoint."); }
        protected override void Dispose(bool disposing) { if (disposing) { _decoder.Dispose(); _hash.Dispose(); } base.Dispose(disposing); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
