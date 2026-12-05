# Apple host Vulkan and graphics compositor

The native Vulkan compositor and host Vulkan driver are **independent of
the guest graphics transport**. The retired Venus/VirGL protocol stack,
guest render node, guest Mesa transport builds, and runtime fallback have
been removed. Neither a Linux guest ICD nor a complete Android swapchain
implementation is implied by choosing this compositor.

| Build | Host compositor | Current guest graphics |
| --- | --- | --- |
| `vulkan` | DiligentCore + KosmicKrisp (Metal 4) | Software Linux desktop until Host GL direct integration is selected; experimental native Android Vulkan HAL |
| `gles` | ANGLE Metal | Existing guest EGL/GLES and virtual DRM |
| Browser | WebGPU ANGLE | Existing generated GLES and guest platform glue; no host Vulkan driver |

MacOS 26 on Apple Silicon or a physical iOS 26 device is required for the
packaged KosmicKrisp compositor. The GLES variant supports the simulator.

## Native builds

```sh
bash scripts/apple/prepare-kosmickrisp.sh --check-patches
bash scripts/apple/prepare-compositor.sh macosx
# Or build just the independent driver:
bash scripts/apple/prepare-kosmickrisp.sh macosx
```

`prepare-compositor.sh` builds pinned KosmicKrisp and a separate
`PodishCompositor.framework` with DiligentCore. The latter links the
former; it does not build a guest protocol renderer or libepoxy.
`PODISH_VULKAN_ARTIFACTS_DIR` (default
`PodishApp/artifacts/vulkan/vulkan`) selects the build/output directory;
`PODISH_VULKAN_DEPS_DIR` selects the source cache. The Mesa patch series
in `scripts/apple/compositor/` preserves legitimate Metal and linear
storage-buffer import, including the shared Metal texture entry points.

```sh
out="$PWD/PodishApp/artifacts/vulkan/vulkan/macosx"
compositor="$out/PodishCompositor.framework/PodishCompositor"
driver="$out/PodishKosmicKrisp.framework/PodishKosmicKrisp"
dotnet Podish.Cli/bin/Release/net12.0/Podish.Cli.dll run --rm \
  --wayland-server --wayland-desktop-size 320x540 --compositor "$compositor" \
  --rootfs "$rootfs" -- /path/to/guest
```

`--compositor` selects only the display renderer, enabling shared GPU
backing and Wayland linear PRIME/explicit sync. Set
`PODISH_SHARED_GPU=1` to expose the independent allocator without a
display. Native Vulkan is enabled separately by the trusted host
`PODISH_DIRECT_VULKAN_LIBRARY="$driver"` environment setting. An invalid
configured driver fails explicitly; it does not silently choose another
graphics transport. See [the Android profile and verified scope](direct-vulkan-android-wsi.md).

The compositor can sample a validated shared fd through imported storage
buffer memory and can wrap compatible host Metal textures. No cross-device
native VkImage or pointer crosses the guest boundary. The shared backing
must be published by a producer conforming to [the epoch contract](shared-gpu-epochs.md).
CPU-rendered Wayland SHM surfaces use separate texture uploads.

## Apple packaging

```sh
PODISH_GRAPHICS_BACKEND=vulkan bash scripts/apple/package-apple.sh --full
PODISH_GRAPHICS_BACKEND=gles bash scripts/apple/package-apple.sh --full
```

The Vulkan app bundles `PodishCompositor.framework` and
`PodishKosmicKrisp.framework`. The optional independent
`PODISH_HOST_ZINK=1` build retains `PodishHostZink.framework`; host
GL integration must use the managed EGL/GLES direct bridge and shared
backing protocol, not a guest virtual command stream. The default
Debian Vulkan-compositor rootfs uses distro software GL and does not
install a custom guest Mesa Vulkan ICD. Native ANGLE and browser
WebGPU continue to use their existing paths.

See [PodishApp build instructions](../PodishApp/README.md) and
[graphics transport changes](graphics-transport-changes.md).
