# Android 13 on Podish

See [Android device product design and GUI preview](android-emulator-product.md) for the shared configuration, platform capabilities and current UI acceptance gates. The [Browser blocking I/O follow-up](browser-blocking-io.md) fixes scheduler completion and records actual Android software boot observations. The [Browser final boot observation](browser-android-final-boot.md) records actual boot property completion at about 750 seconds and the remaining Launcher presentation gate. That is a historical image/run, not the current Browser boot budget: the [Browser timeout policy and product-path retest](browser-tailscale-derp-design.md#712-正式化-browser-guest-超时乘数2026-12-10) records boot completion at T+232.114 s in a 400 s window with the default Browser-only framework timeout multiplier of 5. Set the optional device preference `browserHwTimeoutMultiplier` to 1 for an unscaled boot; Native ignores it.

The first target is an ARM64 API 33 image that can install and launch a small APK, present frames to one display, and receive touch input. The guest boots on Podish's AArch64 Linux runtime. Its Android userspace comes from the pinned ReDroid Android 13 ARM64-only product. Keep the upstream source, Soong output, and generated images outside this repository. The [Android build directory](../android/) holds the manifest, patches, and tooling.

ReDroid supplies a container-oriented Android product and userspace changes for environments without a kernel SELinux implementation. Podish provides the guest mount layout and Binder devices. Keep init, property service, flattened APEX contents, ART, PackageManager, SurfaceFlinger, and input services. The first product omits telephony, Bluetooth, and Google services. Measure the compressed image, writable data at first boot, and RSS before trimming additional packages.

## Guest CPU defaults

Android starts with two vCPUs in Browser and four in Native AArch64 JIT builds.
Use `?devices=android&vcpus=1` or `podish android run --vcpus 1` for a single CPU.
The Native default also applies to `run --android-binder`. Builds that explicitly
disable SMP use one vCPU. Ordinary Linux sessions still default to one vCPU.

## Binder and system startup

`podish run --android-binder` enables three independent guest Binder contexts at `/dev/binder`, `/dev/hwbinder`, and `/dev/vndbinder`. Podish runs Binder entirely in the guest runtime and uses its scheduler for blocked ioctls and poll notifications. The initial ABI is ARM64 Binder protocol 8. Keep the device opt-in because regular Linux guests do not need it.

The ABI covers the mapped transaction buffer, context-manager registration, and synchronous IPC. Use the [Linux Binder UAPI](https://android.googlesource.com/kernel/common/+/c979eb9d818015d7f21188d2a472b8a33cdec016/include/uapi/linux/android/binder.h) for layouts and command numbers. The first Android image uses direct device nodes and a single mount layout. Binderfs, SELinux kernel policy, and the full namespace API are outside the initial scope.

The [Android Binder smoke test](../tests/android/README.md) exercises the Bionic linker, starts ReDroid’s service manager, and checks that a second guest process can list the manager over Binder. The Binder regression tests also cover process-local references, one-way calls, death notifications, and file descriptor transfer.

Boot diagnostics with the pinned ReDroid OCI image and temporary compatibility overlays activated the flattened APEX packages, finished ART preload in Zygote, and started `system_server`. PackageManager scanned the system packages, including Launcher3 QuickStep. Android reached `sys.boot_completed=1`, unlocked user 0, and completed the stock provisioning activity. Launcher3 then resumed as the default HOME activity, gained window focus, and drew its desktop. Boot from a freshly built source image and installation of a test APK remain to be verified. [Image build and launch](../android/README.md)

## Separated Android storage (opt-in)

For an indexed prepared Android image, select the read-only `layerfs` backend
and a distinct native SilkFS store:

```sh
podish android run --config device.json --image /absolute/prepared-image \
  --data-volume /absolute/device-data:/data --data-quota-bytes 8589934592
```

A native build supporting the profile's exact JIT options is required for
`android run`. The equivalent general `run` command uses
`--android-binder --fs-backend layerfs --data-volume /absolute/device-data:/data`
and the usual ReDroid boot arguments. Without an explicit volume, the legacy
temporary overlay launch remains available. Browser device profiles opt in
by specifying their own persistent volume ID and optional logical quota; the
single-device welcome screen assigns a persistent volume to new devices. Each
volume is exclusively leased by its worker and stored in OPFS SilkFS.

`/system`, `/vendor`, and the image root remain immutable. The runtime
pre-attaches ephemeral boot mounts (including `/apex` for activation of
flattened packages from `/system/apex`), while `/data` is independent of the
image and survives a stopped session. Nonempty image directories are not
silently obscured. The storage diagnostics in
[Phase C](silkfs-unification-phase-c.md) verify two real ReDroid early boots,
the `/data/media/0` bind aliases, and a Bionic FUSE probe. The stock fixture
does not establish a full rebuilt vold/MediaProvider or APK lifecycle gate.
The optional `externalStorage` preference supplies
`ro.boot.podish_external_storage=bind|fuse` to an image built with the updated
vold patch; it is not an emulator-level permission bypass or a guarantee that
an unpatched image honors the preference.

## Graphics and input

The initial diagnostic boot uses ReDroid’s software graphics stack. SurfaceFlinger brings up the default display using ANGLE over SwiftShader. A 320 × 540 image from Android’s `screencap` showed the Launcher3 wallpaper, search widget, app icons, and navigation bar. The AArch64 runtime handles `UHADD` in libpng, `FCVTL`, indexed `UMULL` and `FMLA`, and `FCVTNU` in `libhwui`, and indexed `SMLAL` and `SMLAL2` in libjpeg. Host touch delivery still needs verification.

The [Apple host compositor](host-vulkan-apple.md) is independent of the
guest driver. `--compositor /path/to/PodishCompositor.framework/PodishCompositor`
selects it for a macOS CLI Wayland window. The guest graphics profile is
separate: default software, explicit WebGPU, or experimental direct
native Vulkan. The retired virtual GPU transport is no longer exposed.

The [generated native Vulkan bridge](direct-vulkan-bridge.md) uses a
compiler-free AArch64 ELF with authoritative managed pointer, object and
synchronization translation. The [stock Android HAL](direct-vulkan-hal.md)
now implements the real core device dispatch needed for stock libvulkan
device creation, real GPU graphics/compute/transfer and readback within
its validated feature domain. See [core and WSI status](direct-vulkan-android-wsi.md)
for current limitations and actual Bionic probes.

The [generated GLES bridge](generated-gles-bridge.md) preserves the
Native ANGLE and browser WebGPU paths, including their platform adapters.

On Apple silicon with macOS 26 or later, `podish android run` can select [Host GL](direct-host-gl.md)
with `--host-gl-adapters` and `--compositor`. Build the guest adapters
with `graphics/build-android-generated-glue.sh` and pass its `egl`
output directory. Use the [Apple Vulkan compositor](host-vulkan-apple.md)
and a Host GL backend that supports shared linear buffers. For Host Zink,
set `PODISH_HOST_GL_BACKEND=zink`, `PODISH_HOST_ZINK_LIBRARY`, and
`PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY` before launching.

```sh
podish android run --config device.json --image /absolute/prepared-image \
  --data-volume /absolute/device-data:/data \
  --host-gl-adapters /absolute/host-gl/egl --compositor /absolute/PodishCompositor
```

The selected Android EGL adapters are mounted read-only at boot. The
prepared image supplies the independent Podish gralloc and Wayland HWC.

### Android display timing

New devices request 60 FPS. The `fps` field also accepts 30 and 15. Existing
profiles retain their value. The Browser device editor and macOS launcher
expose the same limit. A single CLI run can override the saved value
with `podish android run --config device.json --image /path/to/image --fps 30`.

On macOS 14 and later, the SDL Metal view supplies a CADisplayLink on a
separate run loop. Browser uses the window's requestAnimationFrame and a
single timestamp slot in the shared frame area. The owning worker converts
the edge to guest monotonic time using its age across the two JS time origins.
The HWC reads the latest edge from `/dev/podish-vsync` as an eight-byte
little-endian guest CLOCK_MONOTONIC nanosecond value. A slow consumer skips
older edges. The primary display's HWC eventControl enables callbacks.
The composer selects host edges at the requested cadence and uses an absolute
timer after two missing periods, including while a window is hidden. A new
host edge restores display timing. Presentation fences still report the
actual outcome of each submitted frame. The refresh limit alone cannot
guarantee application throughput.

The image build includes the new HWC. For an existing Native image, use
`--hwcomposer /path/to/hwcomposer.podish.so` to mount the output of
`android/build-wayland-hwc.sh` read-only. The Browser release bundle mounts
its HWC over an existing Podish composer, including for software display.
A legacy composer or a runtime without the clock device uses ReDroid timing.
Check `logcat -s PodishWaylandHwc:I` during startup for `Host vsync active`.
Run the deterministic cadence tests on a host with a C11 compiler.

```sh
cc -std=c11 -Wall -Wextra -Werror tests/android/vsync-cadence.c -o /tmp/vsync-cadence
/tmp/vsync-cadence
```

### Android service startup

Native ReDroid sessions without a Bluetooth HAL disable Bluetooth and BLE
feature declarations in the merged permissions index. The Bluetooth APEX
remains available for the Android boot class path.

During emulated boot, SystemUI service initialization can exceed Android
13's 20-second foreground service timeout. Podish Native Android boots
apply a minimum `ro.hw_timeout_multiplier` of 4 to the session's merged
`/system/build.prop`, giving that watchdog at least 80 seconds. The Android
property also scales the default input dispatch timeout from 5 to at least
20 seconds. The image files and persistent
data volume remain unchanged by this override. Browser continues to use
`browserHwTimeoutMultiplier` with a default of 5. A blocked service can
still trigger an ANR.

### Wayland presentation

The Android HWC1 adapter returns the preceding frame's retire fence to
SurfaceFlinger. When all eight Wayland buffer slots or all presentation
feedback slots are busy, the HWC waits for the reader to release a slot
before submitting the replacement. Skipping this submission can leave
SurfaceFlinger waiting for a frame that only it can produce. The wait
releases the connection mutex and uses a two-second monotonic deadline.
If the reader stalls, disconnecting lets the host retire the last buffer
after GPU use ends. The direct Vulkan probes retain their nonblocking
slot allocation.

Test frame and feedback slot exhaustion, disconnect and timeout on the host.

```sh
cc -std=gnu11 -Wall -Wextra -Werror -pthread -Itests/android/stubs tests/android/hwc-backpressure.c -o /tmp/hwc-test
/tmp/hwc-test
```

The experimental direct Vulkan profile uses actual HIDL allocator/mapper,
independent PGR1 backing, optimal render images and GPU release-copy.
The compositor imports the same emulator-owned allocation and retires
its actual GPU reads. The next producer write is arbitrated by a
[shared epoch contract](shared-gpu-epochs.md), not by guest fence claims.
Three native frames and retire/reacquire have been validated on two
producer drivers. Actual AImageReader and Android surface creation pass;
the stock surface-format/swapchain path waits for real SurfaceFlinger.
Stock ANGLE RenderEngine currently fails on unsupported Vulkan extensions.

The end-to-end gate remains a real APK and Android SurfaceFlinger
swapchain with repeated hardware frames and input. Do not claim full
desktop/game/GPU compatibility from the current headless and compositor
probes.
