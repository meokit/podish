using System.Globalization;
using System.Text.Json;
using Fiberish.Core;
using Fiberish.Core.Net;

namespace Podish.Core;

/// <summary>V1 device preferences, separate from session identity and guest data.</summary>
public sealed class AndroidDeviceConfig
{
    // Logical file-size limit for independent Android /data storage, not a
    // memory reservation or a promise of physical backing capacity.
    public const long DefaultPersistentDataQuotaBytes = 4L * 1024 * 1024 * 1024;
    private const long MaxSafeQuotaBytes = 9007199254740991L;
    private static readonly JsonElement Contract = LoadContract();
    private static JsonElement Policy => Contract.GetProperty("browser");

    private AndroidDeviceConfig(string name, string imagePath, int memoryMiB, string orientation, int fps, string? dataVolumeId, long dataQuotaBytes, string externalStorage, int browserHwTimeoutMultiplier)
    {
        Name = name;
        ImagePath = imagePath;
        MemoryMiB = memoryMiB;
        Orientation = orientation;
        Fps = fps;
        DataVolumeId = dataVolumeId;
        DataQuotaBytes = dataQuotaBytes;
        ExternalStorage = externalStorage;
        BrowserHwTimeoutMultiplier = browserHwTimeoutMultiplier;
    }

    public string Name { get; }
    public string ImagePath { get; }
    public int MemoryMiB { get; }
    public string Orientation { get; }
    public int Fps { get; }
    public string? DataVolumeId { get; }
    public long DataQuotaBytes { get; }
    public string ExternalStorage { get; }
    public int BrowserHwTimeoutMultiplier { get; }
    public int Width => Policy.GetProperty("orientations").GetProperty(Orientation).GetProperty("width").GetInt32();
    public int Height => Policy.GetProperty("orientations").GetProperty(Orientation).GetProperty("height").GetInt32();
    public int Dpi => Policy.GetProperty("dpi").GetInt32();
    public static AndroidDeviceConfig Default => Parse(Contract.GetProperty("defaults").GetRawText());

    public static AndroidDeviceConfig Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        if (json.Length > 4096)
            throw new ArgumentException("Device configuration is too large.");
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Device configuration must be a JSON object.");
        var required = Contract.GetProperty("defaults").EnumerateObject()
            .Select(p => p.Name).ToArray();
        var allowed = required.Concat(Contract.GetProperty("optional").EnumerateObject()
            .Select(p => p.Name)).ToHashSet(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            if (!allowed.Remove(property.Name))
                throw new ArgumentException($"Unknown or duplicate device field: {property.Name}");
        if (required.Any(allowed.Contains))
            throw new ArgumentException("Missing required device fields.");
        if (root.GetProperty("version").GetInt32() != Contract.GetProperty("version").GetInt32())
            throw new ArgumentException("Unsupported Android device configuration version.");

        var name = root.GetProperty("name").GetString() ?? "";
        if (name.Length is < 1 or > 60 || name != name.Trim() || name.Any(char.IsControl))
            throw new ArgumentException("Device name must be 1–60 trimmed printable characters.");
        var path = root.GetProperty("imagePath").GetString() ?? "";
        if (!IsPreparedImagePath(path))
            throw new ArgumentException("Use a same-origin prepared image.json path (e.g. /android/image.json).");
        var memory = root.GetProperty("memoryMiB").GetInt32();
        if (!Policy.GetProperty("memoryMiB").EnumerateArray().Any(x => x.GetInt32() == memory))
            throw new ArgumentException("Unsupported guest memory budget.");
        var orientation = root.GetProperty("orientation").GetString() ?? "";
        if (!Policy.GetProperty("orientations").TryGetProperty(orientation, out _))
            throw new ArgumentException("Unsupported display orientation.");
        var fps = root.GetProperty("fps").GetInt32();
        if (!Policy.GetProperty("fps").EnumerateArray().Any(x => x.GetInt32() == fps))
            throw new ArgumentException("Unsupported requested frame rate.");
        var id = root.TryGetProperty("dataVolumeId", out var idValue) ? idValue.GetString() : null;
        if (id != null && (id.Length is < 1 or > 80 || !id.All(IsPathCharacter)))
            throw new ArgumentException("Invalid data volume ID.");
        var quota = root.TryGetProperty("dataQuotaBytes", out var quotaValue) ? quotaValue.GetInt64()
            : id != null ? DefaultPersistentDataQuotaBytes : 0;
        if (quota < 0 || quota > MaxSafeQuotaBytes || (quota != 0 && id == null))
            throw new ArgumentException("A data quota requires a persistent data volume ID and a nonnegative safe integer.");
        var external = root.TryGetProperty("externalStorage", out var externalValue)
            ? externalValue.GetString() : "guest";
        if (external is not ("guest" or "bind" or "fuse"))
            throw new ArgumentException("Unsupported external storage mode.");
        var multiplier = Contract.GetProperty("optional").GetProperty("browserHwTimeoutMultiplier").GetInt32();
        if (root.TryGetProperty("browserHwTimeoutMultiplier", out var multiplierValue) &&
            (multiplierValue.ValueKind != JsonValueKind.Number || !multiplierValue.TryGetInt32(out multiplier)
             || !Policy.GetProperty("hwTimeoutMultipliers").EnumerateArray().Any(x => x.GetInt32() == multiplier)))
            throw new ArgumentException("Unsupported Browser hardware timeout multiplier (expected integer 1–10).");
        return new AndroidDeviceConfig(name, path, memory, orientation, fps, id, quota, external, multiplier);
    }

    // The browser's trimmed CoreCLR build need not carry the regex engine
    // just for this deliberately small, same-origin path grammar.
    private static bool IsPreparedImagePath(string path)
    {
        if (path.Length is < 1 or > 512 || path[0] != '/') return false;
        var rest = path.AsSpan(1);
        while (true)
        {
            int slash = rest.IndexOf('/');
            if (slash < 0) return rest.SequenceEqual("image.json");
            var part = rest[..slash];
            if (part.IsEmpty || !IsPathCharacter(part[0])) return false;
            foreach (char c in part)
                if (!IsPathCharacter(c) && c != '.') return false;
            rest = rest[(slash + 1)..];
        }
    }

    private static bool IsPathCharacter(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '_' or '-';

    private static JsonElement LoadContract()
    {
        using var stream = typeof(AndroidDeviceConfig).Assembly.GetManifestResourceStream("Podish.Android.DeviceV1")
            ?? throw new InvalidOperationException("Missing Android device contract.");
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.Clone();
    }

    private string[] BootArguments(bool browser, bool hardwareDisplay)
    {
        List<string> args = ["androidboot.hardware=redroid", "androidboot.podish=1"];
        if (browser) args.Add("androidboot.podish_wasm=1");
        args.AddRange(["androidboot.use_memfd=1", "androidboot.redroid_gpu_mode=guest", "androidboot.podish_wayland=1"]);
        if (browser) args.Add($"androidboot.podish_webgpu={(hardwareDisplay ? 1 : 0)}");
        if (ExternalStorage != "guest") args.Add($"androidboot.podish_external_storage={ExternalStorage}");
        args.AddRange([
            $"androidboot.redroid_width={Width}", $"androidboot.redroid_height={Height}",
            $"androidboot.redroid_dpi={Dpi}", $"androidboot.redroid_fps={Fps}"
        ]);
        return args.ToArray();
    }

    internal PodishRunSpec CreateBrowserSpec(string imageUrl, ushort rows, ushort cols,
        Action<KernelRuntime, KernelScheduler, UTSNamespace?, int> configureDaemons, bool hardwareDisplay = false,
        ContainerFileSystemMount? dataMount = null)
    {
        return new PodishRunSpec
        {
            Name = "browser-android",
            Hostname = "browser-android",
            Rootfs = imageUrl,
            Exe = "/init",
            ExeArgs = BootArguments(browser: true, hardwareDisplay),
            AndroidBinder = true,
            FileSystemMounts = dataMount == null ? [] : [dataMount],
            MemoryQuotaBytes = MemoryMiB * 1024L * 1024L,
            AArch64VirtualCpuCount = Policy.GetProperty("vcpus").GetInt32(),
            CpuOptions = Policy.GetProperty("cpuOptions").EnumerateArray().Select(x => x.GetString()!).ToArray(),
            WaylandServer = true,
            WaylandDesktopWidth = Width,
            WaylandDesktopHeight = Height,
            ConfigureVirtualDaemons = configureDaemons,
            Interactive = true,
            Tty = true,
            TerminalRows = rows,
            TerminalCols = cols,
            NetworkMode = NetworkMode.Private
        };
    }

    /// <summary>Structured arguments to the existing native CLI run handler. Never a host shell string.</summary>
    public string[] NativeSoftwareRunArguments(string image, string? dataVolume = null, long? quotaBytes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        if (image.StartsWith('-') || image.Any(char.IsControl))
            throw new ArgumentException("Specify a trusted native image reference or prepared OCI store directory.");
        if (dataVolume == null && (DataVolumeId != null || quotaBytes.HasValue))
            throw new ArgumentException("Specify --data-volume HOST_DIRECTORY:/data for a persistent native device.");
        if (dataVolume != null && (!dataVolume.EndsWith(":/data", StringComparison.Ordinal) ||
                                   !Path.IsPathFullyQualified(dataVolume[..^6])))
            throw new ArgumentException("Android data volume must be an absolute HOST_DIRECTORY:/data.");
        var quota = quotaBytes ?? (DataVolumeId != null ? DataQuotaBytes : DefaultPersistentDataQuotaBytes);
        if (quota < 0 || quota > MaxSafeQuotaBytes)
            throw new ArgumentException("Data quota must be a nonnegative safe integer.");
        List<string> args = [
            "run", "--rm", "--android-binder", "--network", "private", "--platform", "linux/arm64",
            "--fs-backend", dataVolume == null ? "overlay-tmpfs" : "layerfs", "--wayland-server",
            "--wayland-desktop-size", FormattableString.Invariant($"{Width}x{Height}"),
            "--memory", MemoryMiB.ToString(CultureInfo.InvariantCulture) + "M",
            "--vcpus", Policy.GetProperty("vcpus").GetInt32().ToString(CultureInfo.InvariantCulture)
        ];
        if (dataVolume != null)
        {
            args.AddRange(["--data-volume", dataVolume, "--data-volume-format", "silkfs"]);
            args.AddRange(["--data-quota-bytes", quota.ToString(CultureInfo.InvariantCulture)]);
        }
        foreach (var option in Policy.GetProperty("cpuOptions").EnumerateArray())
            args.AddRange(["--cpu-opt", option.GetString()!]);
        args.AddRange([image, "/init", .. BootArguments(browser: false, hardwareDisplay: false)]);
        return args.ToArray();
    }
}
