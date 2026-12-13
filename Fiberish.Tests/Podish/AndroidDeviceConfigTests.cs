using System.Text.Json;
using Podish.Core;
using Xunit;

namespace Fiberish.Tests.Podish;

public sealed class AndroidDeviceConfigTests
{
    private const string DefaultJson = """
        {"version":1,"name":"Pocket 13","imagePath":"/android/image.json","memoryMiB":1536,"orientation":"landscape","fps":30}
        """;

    [Fact]
    public void OptionalHwcBindsReadOnlyForBothNativeBackends()
    {
        var device = AndroidDeviceConfig.Default;
        var hwc = Path.GetFullPath("hwcomposer.podish.so");
        foreach (var args in new[] { device.NativeSoftwareRunArguments("image", hwcPath: hwc),
                     device.NativeHostGlRunArguments("image", "egl", "compositor", hwcPath: hwc) })
        {
            int mount = Array.IndexOf(args, hwc + ":/vendor/lib64/hw/hwcomposer.podish.so:ro");
            Assert.InRange(mount, 1, Array.IndexOf(args, "image") - 1);
            Assert.Equal("--volume", args[mount - 1]);
        }
    }

    [Fact]
    public void FrameRateOverrideOnlyAffectsThisRun()
    {
        var device = AndroidDeviceConfig.Parse(DefaultJson, 60);
        Assert.Contains("androidboot.redroid_fps=60", device.NativeSoftwareRunArguments("image"));
        Assert.Equal(30, AndroidDeviceConfig.Parse(DefaultJson).Fps);
        Assert.Throws<ArgumentException>(() => AndroidDeviceConfig.Parse(DefaultJson, 0));
        Assert.Throws<ArgumentException>(() => AndroidDeviceConfig.Parse(DefaultJson.Replace("30", "61"), 15));
    }

    [Fact]
    public void DefaultBrowserUses960x540At60Hz()
    {
        var device = AndroidDeviceConfig.Default;
        var spec = device.CreateBrowserSpec("http://localhost/android/image.json", 24, 80, (_, _, _, _) => {});
        Assert.Equal("/init", spec.Exe);
        Assert.Equal(1536L * 1024 * 1024, spec.MemoryQuotaBytes);
        Assert.Equal(2, spec.AArch64VirtualCpuCount);
        Assert.Equal(new[] { "JitMode=exact", "BlockCacheSize=64m", "GlobalBlockCacheSize=384m", "WasmJitBatch=1", "WasmJitBatchSlots=4096", "JitHotThreshold=2048" }, spec.CpuOptions);
        Assert.True(spec.AndroidBinder);
        Assert.True(spec.WaylandServer);
        Assert.Equal(960, spec.WaylandDesktopWidth);
        Assert.Equal(540, spec.WaylandDesktopHeight);
        Assert.Equal(new[] {
            "androidboot.hardware=redroid", "androidboot.podish=1", "androidboot.podish_wasm=1",
            "androidboot.use_memfd=1", "androidboot.redroid_gpu_mode=guest", "androidboot.podish_wayland=1",
            "androidboot.podish_webgpu=0", "androidboot.redroid_width=960", "androidboot.redroid_height=540",
            "androidboot.redroid_dpi=120", "androidboot.redroid_fps=60"
        }, spec.ExeArgs);
        Assert.Contains("androidboot.podish_webgpu=1", device.CreateBrowserSpec("http://localhost/android/image.json",
            24, 80, (_, _, _, _) => {}, true).ExeArgs);
    }

    [Fact]
    public void TailnetDnsIsProjectedToAndroidStaticLinkProperties()
    {
        var device = AndroidDeviceConfig.Default;
        string[] dns = ["100.100.100.100"];
        var spec = device.CreateBrowserSpec("http://localhost/android/image.json", 24, 80,
            (_, _, _, _) => {}, dnsServers: dns);
        Assert.Contains("androidboot.redroid_net_ndns=1", spec.ExeArgs);
        Assert.Contains("androidboot.redroid_net_dns1=100.100.100.100", spec.ExeArgs);
        Assert.Contains("androidboot.redroid_net_ndns=1", spec.ExeArgs);
        Assert.Equal(dns, spec.Dns);
        var native = device.NativeSoftwareRunArguments("localhost/podish-android:test", dnsServers: dns);
        Assert.Contains("androidboot.redroid_net_dns1=100.100.100.100", native);
        Assert.Equal("100.100.100.100", native[native.ToList().IndexOf("--dns") + 1]);

        Assert.Throws<ArgumentException>(() => device.CreateBrowserSpec(
            "http://localhost/android/image.json", 24, 80, (_, _, _, _) => {},
            dnsServers: ["not-an-address"]));
        Assert.Throws<ArgumentException>(() => device.CreateBrowserSpec(
            "http://localhost/android/image.json", 24, 80, (_, _, _, _) => {},
            dnsServers: ["1.1.1.1", "8.8.8.8", "9.9.9.9"]));
    }

    [Fact]
    public void NativeTailnetIsExplicitAndUsesPrivateNetwork()
    {
        var device = AndroidDeviceConfig.Default;
        Assert.DoesNotContain("--tailscale", device.NativeSoftwareRunArguments("image"));
        var args = device.NativeSoftwareRunArguments("image", tailscale: true);
        Assert.Contains("--tailscale", args);
        Assert.Equal("private", args[Array.IndexOf(args, "--network") + 1]);
        Assert.True(Array.IndexOf(args, "--tailscale") < Array.IndexOf(args, "image"));
    }

    [Fact]
    public void NativeHostGlBindsAdaptersBeforeImageAndSelectsGuestDriver()
    {
        var device = AndroidDeviceConfig.Default;
        var adapterDirectory = Path.GetFullPath("host-gl-adapters");
        var compositor = Path.GetFullPath("PodishCompositor");
        var args = device.NativeHostGlRunArguments("image", adapterDirectory, compositor);
        var imageIndex = Array.IndexOf(args, "image");

        Assert.Equal(new[] { "--gles", "--compositor", compositor, "--volume", $"{adapterDirectory}:/vendor/lib64/egl:ro" },
            args[(imageIndex - 5)..imageIndex]);
        Assert.Contains("androidboot.podish_host_gl=1", args[(imageIndex + 2)..]);
        Assert.Contains("JitMode=exact", args);
        Assert.Contains("androidboot.redroid_fps=60", args);

        var software = device.NativeSoftwareRunArguments("image");
        Assert.DoesNotContain("--gles", software);
        Assert.DoesNotContain("androidboot.podish_host_gl=1", software);
    }

    [Fact]
    public void NativeCpuPolicyRespectsBuildAndOverride()
    {
        var device = AndroidDeviceConfig.Default;
        var args = device.NativeSoftwareRunArguments("image");
#if FIBER_AARCH64_SMP
        Assert.Equal("4", args[Array.IndexOf(args, "--vcpus") + 1]);
#else
        Assert.Equal("1", args[Array.IndexOf(args, "--vcpus") + 1]);
#endif
        var solo = device.NativeSoftwareRunArguments("image", virtualCpus: 1);
        Assert.Equal("1", solo[Array.IndexOf(solo, "--vcpus") + 1]);
        var hostGl = device.NativeHostGlRunArguments("image", "egl", "compositor", virtualCpus: 1);
        Assert.Equal("1", hostGl[Array.IndexOf(hostGl, "--vcpus") + 1]);
    }

    [Fact]
    public void BrowserAndNativeReceiveIdenticalPortableSettings()
    {
        var device = AndroidDeviceConfig.Parse(DefaultJson.Replace("1536", "2048")
            .Replace("landscape", "portrait").Replace("\"fps\":30", "\"fps\":15"));
        var spec = device.CreateBrowserSpec("http://localhost/android/image.json", 24, 80, (_, _, _, _) => {});
        var args = device.NativeSoftwareRunArguments("localhost/podish-android:test");
        Assert.Equal(2048L * 1024 * 1024, spec.MemoryQuotaBytes);
        Assert.Equal(540, spec.WaylandDesktopWidth);
        Assert.Equal(960, spec.WaylandDesktopHeight);
        Assert.Contains("2048M", args);
        Assert.Contains("540x960", args);
        Assert.Contains("androidboot.redroid_fps=15", args);
        Assert.Contains("private", args);
        Assert.DoesNotContain("androidboot.podish_wasm=1", args);
        foreach (var value in spec.ExeArgs.Where(x => !x.Contains("podish_wasm") && !x.Contains("podish_webgpu")))
            Assert.Contains(value, args);
        foreach (var option in spec.CpuOptions)
            if (option.StartsWith("WasmJitBatch=") || option.StartsWith("WasmJitBatchSlots=") || option.StartsWith("JitHotThreshold=")) Assert.DoesNotContain(option, args);
            else Assert.Contains(option, args);
    }

    [Fact]
    public void BrowserHostNavigationIsOptInAndDoesNotChangeNativeArguments()
    {
        var normal = AndroidDeviceConfig.Parse(DefaultJson);
        var hostKeys = AndroidDeviceConfig.Parse(DefaultJson.TrimEnd()[..^1] +
            ",\"browserHostNavigation\":true}");
        Assert.False(normal.BrowserHostNavigation);
        Assert.True(hostKeys.BrowserHostNavigation);
        Assert.Equal(normal.NativeSoftwareRunArguments("image"), hostKeys.NativeSoftwareRunArguments("image"));
        Assert.Throws<ArgumentException>(() => AndroidDeviceConfig.Parse(DefaultJson.TrimEnd()[..^1] +
            ",\"browserHostNavigation\":1}"));
    }

    [Fact]
    public void BrowserTimeoutMultiplierDefaultsToFiveAndDoesNotChangeNativeArguments()
    {
        var normal = AndroidDeviceConfig.Parse(DefaultJson);
        var unscaled = AndroidDeviceConfig.Parse(DefaultJson.TrimEnd()[..^1] +
            ",\"browserHwTimeoutMultiplier\":1}");
        Assert.Equal(5, normal.BrowserHwTimeoutMultiplier);
        Assert.Equal(1, unscaled.BrowserHwTimeoutMultiplier);
        Assert.Equal(normal.NativeSoftwareRunArguments("image"), unscaled.NativeSoftwareRunArguments("image"));
        Assert.DoesNotContain(normal.CreateBrowserSpec("http://localhost/android/image.json", 24, 80,
            (_, _, _, _) => {}).ExeArgs, a => a.Contains("hw_timeout_multiplier"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("11")]
    [InlineData("1.5")]
    [InlineData("\"5\"")]
    [InlineData("null")]
    public void RejectsInvalidBrowserTimeoutMultiplier(string value) =>
        Assert.Throws<ArgumentException>(() => AndroidDeviceConfig.Parse(DefaultJson.TrimEnd()[..^1] +
            ",\"browserHwTimeoutMultiplier\":" + value + "}"));

    [Theory]
    [InlineData("https://example.com/image.json")]
    [InlineData("//evil/image.json")]
    [InlineData("/a/../image.json")]
    [InlineData("/%2e%2e/image.json")]
    [InlineData("/image.json?token=private")]
    [InlineData("/image.json\n")]
    public void RejectsNonLocalAndMalformedImagePaths(string path)
    {
        var json = DefaultJson.Replace("\"/android/image.json\"", JsonSerializer.Serialize(path));
        Assert.ThrowsAny<ArgumentException>(() => AndroidDeviceConfig.Parse(json));
    }

    [Theory]
    [InlineData("\"version\":1", "\"version\":2")]
    [InlineData("\"version\":1", "\"version\":1,\"version\":1")]
    [InlineData("\"version\":1", "\"version\":1,\"unexpected\":true")]
    [InlineData("1536", "256")]
    [InlineData("landscape", "__proto__")]
    [InlineData("\"fps\":30", "\"fps\":61")]
    public void RejectsInvalidVersionOrPreferences(string original, string replacement) =>
        Assert.ThrowsAny<ArgumentException>(() => AndroidDeviceConfig.Parse(DefaultJson.Replace(original, replacement)));

    [Fact]
    public void PersistentProfileUsesExplicitNativeStoreAndOptionalGuestMode()
    {
        var device = AndroidDeviceConfig.Parse(DefaultJson.Replace("\"fps\":30",
            "\"fps\":30,\"dataVolumeId\":\"device-one\",\"dataQuotaBytes\":8192,\"externalStorage\":\"fuse\""));
        Assert.Equal("device-one", device.DataVolumeId);
        Assert.Equal(8192L, device.DataQuotaBytes);
        Assert.Throws<ArgumentException>(() => device.NativeSoftwareRunArguments("image"));
        Assert.Throws<ArgumentException>(() => device.NativeSoftwareRunArguments("image", "/host:/other"));
        var path = Path.GetFullPath("volume") + ":/data";
        var args = device.NativeSoftwareRunArguments("image", path);
        Assert.Contains("layerfs", args);
        Assert.Contains(path, args);
        Assert.Contains("silkfs", args);
        Assert.Contains("8192", args);
        Assert.Contains("androidboot.podish_external_storage=fuse", args);
    }

    [Fact]
    public void PersistentDefaultsAreFiniteAndIndependentOfGuestMemory()
    {
        const long defaultQuota = 4L * 1024 * 1024 * 1024;
        var device = AndroidDeviceConfig.Parse(DefaultJson.TrimEnd()[..^1] + ",\"dataVolumeId\":\"device-one\"}");
        var path = Path.GetFullPath("volume") + ":/data";
        Assert.Equal(defaultQuota, AndroidDeviceConfig.DefaultPersistentDataQuotaBytes);
        Assert.Equal(defaultQuota, device.DataQuotaBytes);
        Assert.Equal(1536, device.MemoryMiB);
        Assert.Contains("4294967296", device.NativeSoftwareRunArguments("image", path));
        // A native-only mount gets the same default without requiring a
        // Browser data-volume ID in the portable device config.
        Assert.Contains("4294967296", AndroidDeviceConfig.Default.NativeSoftwareRunArguments("image", path));
        Assert.Equal(0, AndroidDeviceConfig.Default.DataQuotaBytes);
        Assert.DoesNotContain("--data-quota-bytes", AndroidDeviceConfig.Default.NativeSoftwareRunArguments("image"));
    }

    [Fact]
    public void PersistentQuotaOverrideAndExplicitLegacyUnlimitedRemainSupported()
    {
        var device = AndroidDeviceConfig.Parse(DefaultJson.TrimEnd()[..^1] +
            ",\"dataVolumeId\":\"device-one\",\"dataQuotaBytes\":0}");
        var path = Path.GetFullPath("volume") + ":/data";
        Assert.Equal(0, device.DataQuotaBytes);
        var args = device.NativeSoftwareRunArguments("image", path);
        Assert.Equal("0", args[Array.IndexOf(args, "--data-quota-bytes") + 1]);
        args = device.NativeSoftwareRunArguments("image", path, 8192);
        Assert.Equal("8192", args[Array.IndexOf(args, "--data-quota-bytes") + 1]);
        Assert.Throws<ArgumentException>(() => device.NativeSoftwareRunArguments("image", path, -1));
        Assert.Throws<ArgumentException>(() => device.NativeSoftwareRunArguments("image", path, 9007199254740992L));
    }

    [Theory]
    [InlineData("\"dataVolumeId\":\"../volume\"")]
    [InlineData("\"dataQuotaBytes\":1")]
    [InlineData("\"dataVolumeId\":\"valid\",\"dataQuotaBytes\":-1")]
    [InlineData("\"dataVolumeId\":\"valid\",\"dataQuotaBytes\":9007199254740992")]
    [InlineData("\"externalStorage\":\"unknown\"")]
    [InlineData("\"dataVolumeId\":null,\"dataVolumeId\":\"duplicate\"")]
    public void RejectsInvalidOptionalStorageFields(string fields) =>
        Assert.Throws<ArgumentException>(() => AndroidDeviceConfig.Parse(DefaultJson.TrimEnd()[..^1] + "," + fields + "}"));

    [Fact]
    public void RejectsNativeImageOptionInjection() =>
        Assert.ThrowsAny<ArgumentException>(() => AndroidDeviceConfig.Default.NativeSoftwareRunArguments("--rootfs"));
}
