using System.Globalization;
using System.Text;
using Fiberish.Core;
using Fiberish.VFS;

namespace Podish.Core;

/// <summary>Per-session Android boot properties for Browser's merged, immutable image index.</summary>
internal static class AndroidBrowserBootProperties
{
    private const string Path = "/system/build.prop";
    private const string Property = "ro.hw_timeout_multiplier";
    private const string MainKeysProperty = "qemu.hw.mainkeys";

    public static void ApplyTimeoutMultiplier(LayerIndex index, ILayerContentProvider provider, int multiplier, bool hostNavigation = false)
    {
        if (multiplier is < 1 or > 10)
            throw new ArgumentOutOfRangeException(nameof(multiplier));
        // Images without /system/build.prop are not Android guests (synthetic or
        // non-Android browser fixtures), so there is nothing to scale. A present but
        // unusable file is still an error: that one is a corrupted Android image.
        if (!index.TryGetEntry(Path, out var entry))
            return;
        if (entry.Type != InodeType.File || entry.Size > 1024 * 1024)
            throw new ContainerConfigurationException($"Browser Android requires a regular {Path} (at most 1 MiB).");

        var bytes = new byte[(int)entry.Size];
        if (bytes.Length != 0 && (!provider.TryRead(entry, 0, bytes, out int read) || read != bytes.Length))
            throw new ContainerConfigurationException($"Could not read {Path} for Browser Android boot properties.");

        // Keep existing file metadata and all unrelated property lines. Replace the
        // backing data only in this session's merged index, before init reads it.
        var encoding = new UTF8Encoding(false, true);
        var text = encoding.GetString(bytes);
        var lines = text.Split('\n').Where(line =>
        {
            var candidate = line.AsSpan().Trim().TrimStart('\uFEFF');
            int equals = candidate.IndexOf('=');
            if (equals < 0) return true;
            var key = candidate[..equals].Trim();
            return !key.SequenceEqual(Property) && (!hostNavigation || !key.SequenceEqual(MainKeysProperty));
        });
        var updated = string.Join("\n", lines);
        if (updated.Length != 0 && !updated.EndsWith('\n'))
            updated += "\n";
        updated += Property + "=" + multiplier.ToString(CultureInfo.InvariantCulture) + "\n";
        // Android DisplayPolicy recognizes the emulator's physical navigation
        // keys via this property. Keep the system's original bar on legacy or
        // diagnostic launches; only the product HTML navigation opts in.
        if (hostNavigation) updated += MainKeysProperty + "=1\n";
        var data = encoding.GetBytes(updated);
        index.AddEntry(entry with { InlineData = data, Size = (ulong)data.Length, DataOffset = -1, BlobDigest = "" });
    }
}
