namespace Fiberish.SilkFS;

public sealed class SilkRepository
{
    public SilkRepository(SilkFsOptions options)
    {
        Options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentOutOfRangeException.ThrowIfNegative(options.InlineThresholdBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(options.QuotaBytes);
        if (Options.MetadataVfs == null) Directory.CreateDirectory(Options.RootPath);
        PayloadStore = options.PayloadStore ?? new NativeSilkPayloadStore(Options.LiveDataPath);
        Metadata = new SilkMetadataStore(Options.MetadataPath, Options.MetadataVfs);
    }

    public SilkFsOptions Options { get; }
    public SilkMetadataStore Metadata { get; }
    public ISilkPayloadStore PayloadStore { get; }

    public SilkMetadataSession OpenMetadataSession() => Metadata.OpenSession();

    public void Initialize() => Metadata.Initialize();

    public string GetLiveInodePath(long ino) =>
        PayloadStore.GetHostMappingPath(ino) ?? throw new NotSupportedException("Payload store has no native path.");

    public ISilkOpenHandle OpenLiveInodeHandle(long ino, FileMode mode, FileAccess access) =>
        PayloadStore.Open(ino, mode, access);

    public void EnsureLiveInodeDataFile(long ino)
    {
        using var handle = OpenLiveInodeHandle(ino, FileMode.OpenOrCreate, FileAccess.ReadWrite);
    }

    public byte[]? ReadLiveInodeData(long ino)
    {
        if (!PayloadStore.Exists(ino)) return null;
        using var handle = OpenLiveInodeHandle(ino, FileMode.Open, FileAccess.Read);
        var data = new byte[checked((int)handle.Length)];
        var offset = 0;
        while (offset < data.Length)
        {
            var count = handle.Read(data.AsSpan(offset), offset);
            if (count == 0) throw new EndOfStreamException();
            offset += count;
        }
        return data;
    }

    public void WriteLiveInodeData(long ino, ReadOnlySpan<byte> data)
    {
        using var handle = OpenLiveInodeHandle(ino, FileMode.OpenOrCreate, FileAccess.ReadWrite);
        handle.SetLength(data.Length);
        if (!data.IsEmpty) handle.Write(data, 0);
    }

    public void TruncateLiveInodeData(long ino, long size)
    {
        using var handle = OpenLiveInodeHandle(ino, FileMode.OpenOrCreate, FileAccess.ReadWrite);
        handle.SetLength(Math.Max(0, size));
    }

    public void DeleteLiveInodeData(long ino) => PayloadStore.Delete(ino);
}
