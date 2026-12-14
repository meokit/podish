using System.IO.Compression;

namespace Fiberish.SilkFS;

internal static class SilkMetadataFixture
{
    public static void Install(SilkFsOptions options, int version)
    {
        Directory.CreateDirectory(options.RootPath);
        using var source = typeof(SilkMetadataFixture).Assembly.GetManifestResourceStream($"SilkMetadataV{version}")
            ?? throw new InvalidOperationException($"Missing SilkFS v{version} fixture.");
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        using var dest = File.Open(options.MetadataPath, FileMode.CreateNew, FileAccess.Write);
        gzip.CopyTo(dest);
    }
}
