using System.Globalization;
using System.Text;
using Fiberish.Core;
using Fiberish.VFS;

namespace Podish.Core;

/// <summary>Per-session Android boot properties for the merged, immutable image index.</summary>
internal static class AndroidBootProperties
{
    private const string Path = "/system/build.prop";
    private const string Property = "ro.hw_timeout_multiplier";
    private const string MainKeysProperty = "qemu.hw.mainkeys";

    // The native ReDroid profile retains the Bluetooth APEX for its boot class path,
    // but omits the simulated HCI service. Do not start Bluetooth against a missing HAL.
    public static void ConfigureNativeFeatures(LayerIndex index)
    {
        const string permissions = "/vendor/etc/permissions/";
        const string path = permissions + "podish-hardware.xml";
        if (!index.TryGetEntry(permissions + "redroid-removed-permissions.xml", out _) ||
            index.TryGetEntry(path, out _) ||
            index.GetChildren("/vendor/bin/hw").Any(child =>
                child.Path.StartsWith("/vendor/bin/hw/android.hardware.bluetooth@", StringComparison.Ordinal) ||
                child.Path.StartsWith("/vendor/bin/hw/android.hardware.bluetooth-service", StringComparison.Ordinal)))
            return;

        var data = """
            <permissions>
                <unavailable-feature name="android.hardware.bluetooth" />
                <unavailable-feature name="android.hardware.bluetooth_le" />
            </permissions>
            """u8.ToArray();
        index.AddEntry(new LayerIndexEntry(path, InodeType.File, 0x1a4, Size: (ulong)data.Length, InlineData: data));
    }

    public static void ApplyTimeoutMultiplier(LayerIndex index, ILayerContentProvider provider, int multiplier, bool hostNavigation = false,
        bool preserveHigher = false)
    {
        if (multiplier is < 1 or > 10)
            throw new ArgumentOutOfRangeException(nameof(multiplier));
        // Images without /system/build.prop are not Android guests (synthetic or
        // non-Android browser fixtures), so there is nothing to scale. A present but
        // unusable file is still an error: that one is a corrupted Android image.
        if (!index.TryGetEntry(Path, out var entry))
            return;
        if (entry.Type != InodeType.File || entry.Size > 1024 * 1024)
            throw new ContainerConfigurationException($"Android requires a regular {Path} (at most 1 MiB).");

        var bytes = new byte[(int)entry.Size];
        if (bytes.Length != 0 && (!provider.TryRead(entry, 0, bytes, out int read) || read != bytes.Length))
            throw new ContainerConfigurationException($"Could not read {Path} for Android boot properties.");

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
            if (!key.SequenceEqual(Property)) return !hostNavigation || !key.SequenceEqual(MainKeysProperty);
            if (preserveHigher && int.TryParse(candidate[(equals + 1)..], CultureInfo.InvariantCulture, out var existing)
                && existing > multiplier)
                multiplier = existing;
            return false;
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
