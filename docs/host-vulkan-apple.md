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
`PODISH_KOSMICKRISP_LIBRARY="$driver"` environment setting. The path must
be absolute, and the native host must be Apple ARM64. The direct bridge
uses the ICD resolver and verifies the Vulkan driver identity on every
physical device before creating the guest device node. A missing,
invalid or non-KosmicKrisp configured driver fails explicitly; there
is no system Vulkan loader or alternate driver fallback. See [the Android profile and verified scope](direct-vulkan-android-wsi.md).

Host Zink is also restricted to the same real KosmicKrisp ICD. It uses
`PODISH_HOST_GL_BACKEND=zink`, `PODISH_HOST_ZINK_LIBRARY` and
`PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY` (absolute framework executables).
This selects only the native GL producer, without implicitly exposing
the guest Vulkan device; set `PODISH_KOSMICKRISP_LIBRARY` separately
if guest Direct Vulkan is desired. Both producers use the same native
ICD loading and driver identity check in `KosmicKrispHost`. See
[Direct Host GL](direct-host-gl.md) for the common GL presentation path.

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

## KosmicKrisp-only backend acceptance

The direct bridge does not load a system Vulkan loader. Before exposing a
guest device it creates a temporary native Vulkan 1.2 instance, queries
`VkPhysicalDeviceDriverProperties` and rejects every driver identity other
than `VK_DRIVER_ID_MESA_KOSMICKRISP`. The native instance is then destroyed.
This is a trusted host driver selection check, not authentication of an
arbitrary library. There is no alternate-driver configuration or build
override. The host shader validator and the guest ELF ABI are unchanged.

Selection regression (the fifth argument is optional, solely for a negative
test against another installed ICD; it is not a project dependency):

```sh
tests/vulkan/run-kosmickrisp-selection.sh \
    /path/to/Podish.Cli.dll /path/to/android13-rootfs \
    "$driver" /path/to/Vulkan-Headers/include
```

On Apple M5 Max the native identity query returned driver ID 28 and name
KosmicKrisp. The real installed alternate ICD was refused before guest
execution (exit 1), and the relative-path configuration was rejected.
The actual Bionic Vulkan draw/compute/synchronization and stock loader
three-frame GPU presentation tests passed against KosmicKrisp. Native Core
2456 passed, one existing skip; ELF generator 9/9 and CLI publish passed.
The compositor itself was reused from its existing independent
KosmicKrisp-linked build. Historical alternate-driver measurements in older
experiment documents are not ongoing support commitments.
