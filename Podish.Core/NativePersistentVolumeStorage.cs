using Fiberish.VFS;

namespace Podish.Core;

/// <summary>Native durable byte backing for the same filesystem format used by Browser OPFS.
/// The caller also holds an exclusive directory lease for mount or export.</summary>
internal sealed class NativePersistentVolumeStorage : IPersistentVolumeStorage
{
    public const string FileName = "data.volume";
    private readonly FileStream _stream;

    public NativePersistentVolumeStorage(string path, bool existing = false)
    {
        _stream = new FileStream(path, existing ? FileMode.Open : FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.RandomAccess);
    }

    public long Length => _stream.Length;
    public int Read(long offset, Span<byte> destination) => RandomAccess.Read(_stream.SafeFileHandle, destination, offset);
    public void Write(long offset, ReadOnlySpan<byte> source) => RandomAccess.Write(_stream.SafeFileHandle, source, offset);
    public void Flush() => _stream.Flush(flushToDisk: true);
    public void Dispose() => _stream.Dispose();
}
