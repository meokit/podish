namespace Fiberish.SilkFS;

public enum SilkFsPageCacheMode { Auto, HostMapped, Software }

public sealed record SilkFsOptions
{
    public required string RootPath { get; init; }
    public string MetadataFileName { get; init; } = "metadata.sqlite3";
    public string LiveDataDirName { get; init; } = "live";

    public int InlineThresholdBytes { get; init; } = ReadInlineThreshold();
    public SilkFsPageCacheMode PageCacheMode { get; init; } = ReadPageCacheMode();
    public long QuotaBytes { get; init; }
    public ISilkPayloadStore? PayloadStore { get; init; }
    public string? MetadataVfs { get; init; }

    private static int ReadInlineThreshold() =>
        int.TryParse(Environment.GetEnvironmentVariable("SILKFS_INLINE_THRESHOLD_BYTES"), out var threshold)
            ? threshold : 4096;

    private static SilkFsPageCacheMode ReadPageCacheMode() =>
        Enum.TryParse<SilkFsPageCacheMode>(Environment.GetEnvironmentVariable("SILKFS_PAGE_CACHE_MODE"), true, out var mode)
            ? mode : SilkFsPageCacheMode.Auto;

    public string MetadataPath => Path.Combine(RootPath, MetadataFileName);
    public string LiveDataPath => Path.Combine(RootPath, LiveDataDirName);

    public static SilkFsOptions FromSource(string source, long quotaBytes = 0)
    {
        if (string.IsNullOrWhiteSpace(source))
            throw new ArgumentException("SilkFS source path cannot be empty.", nameof(source));

        return new SilkFsOptions
        {
            RootPath = Path.GetFullPath(source),
            QuotaBytes = quotaBytes
        };
    }
}
