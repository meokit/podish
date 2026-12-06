using Microsoft.Win32.SafeHandles;

namespace Fiberish.SilkFS;

/// <summary>Random-access payload storage, independent of the metadata database.</summary>
public interface ISilkPayloadStore
{
    ISilkOpenHandle Open(long ino, FileMode mode, FileAccess access);
    bool Exists(long ino);
    void Delete(long ino);

    // Optional native mapping capability; software-only stores need not expose a path.
    string? GetHostMappingPath(long ino) => null;
}

public interface ISilkOpenHandle : IDisposable
{
    long Length { get; }
    bool CanRead { get; }
    bool CanWrite { get; }
    int Read(Span<byte> buffer, long offset);
    void Write(ReadOnlySpan<byte> buffer, long offset);
    void SetLength(long length);
    void Flush();
}

public sealed class NativeSilkPayloadStore : ISilkPayloadStore
{
    private readonly string _directory;

    public NativeSilkPayloadStore(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
    }

    public string GetHostMappingPath(long ino) => Path.Combine(_directory, $"{ino}.bin");
    public bool Exists(long ino) => File.Exists(GetHostMappingPath(ino));
    public void Delete(long ino)
    {
        var path = GetHostMappingPath(ino);
        if (File.Exists(path)) File.Delete(path);
    }

    public ISilkOpenHandle Open(long ino, FileMode mode, FileAccess access) =>
        new NativeOpenHandle(File.OpenHandle(GetHostMappingPath(ino), mode, access,
            FileShare.ReadWrite | FileShare.Delete), access);

    private sealed class NativeOpenHandle(SafeFileHandle handle, FileAccess access) : ISilkOpenHandle
    {
        public bool CanRead => (access & FileAccess.Read) != 0;
        public bool CanWrite => (access & FileAccess.Write) != 0;
        public long Length => RandomAccess.GetLength(handle);
        public int Read(Span<byte> buffer, long offset) => RandomAccess.Read(handle, buffer, offset);
        public void Write(ReadOnlySpan<byte> buffer, long offset) => RandomAccess.Write(handle, buffer, offset);
        public void SetLength(long length) => RandomAccess.SetLength(handle, length);
        public void Flush() => RandomAccess.FlushToDisk(handle);
        public void Dispose() => handle.Dispose();
    }
}
