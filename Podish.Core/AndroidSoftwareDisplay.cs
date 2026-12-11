using Fiberish.VFS;

namespace Podish.Core;

/// <summary>
///     Pre-flight checks for the Android software-display profile.
/// </summary>
/// <remarks>
///     The product profile always passes <c>androidboot.podish_wayland=1</c>, but the guest
///     only selects the Wayland HWC when the HAL and its ABI are actually present. Without a
///     check the guest boots into "waiting for the first frame" and the failure looks like a
///     compositor problem. These checks run on the merged image index before <c>/init</c>.
/// </remarks>
public static class AndroidSoftwareDisplay
{
    /// <summary>Guest path of the software Wayland HWC HAL (arm64).</summary>
    public const string HwcGuestPath = "/vendor/lib64/hw/hwcomposer.podish.so";

    /// <summary>Architecture the HAL is built for.</summary>
    public const string RequiredArchitecture = "arm64";

    /// <summary>
    ///     Throws with the concrete path and a fix when the profile cannot present frames.
    /// </summary>
    public static void RequireHwc(IReadOnlyList<LayerIndexEntry> mergedIndex, string? architecture,
        string imageJsonUrl)
    {
        ArgumentNullException.ThrowIfNull(mergedIndex);
        ArgumentException.ThrowIfNullOrWhiteSpace(imageJsonUrl);

        if (!string.Equals(architecture, RequiredArchitecture, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Software display requires an {RequiredArchitecture} Android image, but '{imageJsonUrl}' " +
                $"declares architecture '{architecture ?? "unknown"}'. The guest Wayland HWC " +
                $"'{HwcGuestPath}' is an {RequiredArchitecture} HAL. Use an {RequiredArchitecture} image, " +
                "or start the device with the hardware (WebGPU) display profile.");

        var entry = mergedIndex.FirstOrDefault(candidate =>
            Normalize(candidate.Path) == HwcGuestPath);
        if (entry is null || entry.Type != InodeType.File)
            throw new InvalidOperationException(
                $"Software display requires the guest Wayland HWC at '{HwcGuestPath}', but it is " +
                $"{(entry is null ? "absent from" : "not a regular file in")} the merged image index of " +
                $"'{imageJsonUrl}'. Build it with android/build-wayland-hwc.sh and append it as an overlay " +
                "layer (or use the hardware/WebGPU display profile). The guest cannot select the Wayland " +
                "compositor without it and would otherwise wait for a frame that can never arrive.");
    }

    private static string Normalize(string path)
    {
        var normalized = path.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        return normalized.StartsWith('/') ? normalized : "/" + normalized;
    }
}
