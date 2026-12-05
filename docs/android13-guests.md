# Android 13 on Podish

The first target is an ARM64 API 33 image that can install and launch a small APK, present frames to one display, and receive touch input. The guest boots on Podish's AArch64 Linux runtime. Its Android userspace comes from the pinned ReDroid Android 13 ARM64-only product. Keep the upstream source, Soong output, and generated images outside this repository. The [Android build directory](../android/) holds the manifest, patches, and tooling.

ReDroid supplies a container-oriented Android product and userspace changes for environments without a kernel SELinux implementation. Podish provides the guest mount layout and Binder devices. Keep init, property service, flattened APEX contents, ART, PackageManager, SurfaceFlinger, and input services. The first product omits telephony, Bluetooth, and Google services. Measure the compressed image, writable data at first boot, and RSS before trimming additional packages.

## Binder and system startup

`podish run --android-binder` enables three independent guest Binder contexts at `/dev/binder`, `/dev/hwbinder`, and `/dev/vndbinder`. Podish runs Binder entirely in the guest runtime and uses its scheduler for blocked ioctls and poll notifications. The initial ABI is ARM64 Binder protocol 8. Keep the device opt-in because regular Linux guests do not need it.

The ABI covers the mapped transaction buffer, context-manager registration, and synchronous IPC. Use the [Linux Binder UAPI](https://android.googlesource.com/kernel/common/+/c979eb9d818015d7f21188d2a472b8a33cdec016/include/uapi/linux/android/binder.h) for layouts and command numbers. The first Android image uses direct device nodes and a single mount layout. Binderfs, SELinux kernel policy, and the full namespace API are outside the initial scope.

The [Android Binder smoke test](../tests/android/README.md) exercises the Bionic linker, starts ReDroid’s service manager, and checks that a second guest process can list the manager over Binder. The Binder regression tests also cover process-local references, one-way calls, death notifications, and file descriptor transfer.

Boot diagnostics with the pinned ReDroid OCI image and temporary compatibility overlays activated the flattened APEX packages, finished ART preload in Zygote, and started `system_server`. PackageManager scanned the system packages, including Launcher3 QuickStep. Android reached `sys.boot_completed=1`, unlocked user 0, and completed the stock provisioning activity. Launcher3 then resumed as the default HOME activity, gained window focus, and drew its desktop. Boot from a freshly built source image and installation of a test APK remain to be verified. [Image build and launch](../android/README.md)

## Graphics and input

The initial diagnostic boot uses ReDroid’s software graphics stack. SurfaceFlinger brings up the default display using ANGLE over SwiftShader. A 320 × 540 image from Android’s `screencap` showed the Launcher3 wallpaper, search widget, app icons, and navigation bar. The AArch64 runtime handles `UHADD` in libpng, `FCVTL`, indexed `UMULL` and `FMLA`, and `FCVTNU` in `libhwui`, and indexed `SMLAL` and `SMLAL2` in libjpeg. Host touch delivery still needs verification.

The [Apple Venus integration](guest-vulkan-apple.md) provides the native renderer, virtio-gpu render node at `/dev/dri/renderD129`, DMA-BUF backing, and sync-file fences. On Apple hosts, supply the framework executable to `podish run --venus-renderer /path/to/PodishVenus.framework/PodishVenus` to test it independently of the Debian desktop app. The pinned ReDroid product ships an ARM64 Bionic `vulkan.virtio.so`. With CrOS gralloc selected in a diagnostic probe, that HAL found `/dev/dri/renderD129` and stopped because it requires `VIRTGPU_PARAM_CROSS_DEVICE`. Podish reports that capability as unavailable. Current upstream Mesa makes the parameter optional. Verify an Android build of that driver by enumerating a physical device and submitting a headless Vulkan workload. [ReDroid prebuilts](https://github.com/remote-android/device_redroid-prebuilts/blob/6248d6a71db7222d1b1c4545b90e3850dffca55f/prebuilts.mk) · [Mesa Venus render-node initialization](https://gitlab.freedesktop.org/mesa/mesa/-/blob/mesa-26.2.7/src/virtio/vulkan/vn_renderer_virtgpu.c)

To verify the render node on macOS, build the framework with `bash scripts/apple/prepare-venus.sh macosx` and run the probe below. It checks device discovery and the Venus capset. The ARM64 probe places the ioctl argument and its embedded pointers above 4 GiB.

```sh
rootfs=$(mktemp -d)
zig cc -target aarch64-linux-musl -static -O2 tests/vulkan/venus-uapi-probe.c -o "$rootfs/probe"
renderer="$PWD/PodishApp/artifacts/venus/vulkan/macosx/PodishVenus.framework/PodishVenus"
dotnet Podish.Cli/bin/Debug/net12.0/Podish.Cli.dll run --rm --rootfs "$rootfs" \
    --venus-renderer "$renderer" --kmsdrm-devices-only /probe --kms --direct
```

### Podish Vulkan transport

`--venus-renderer` also creates `/dev/podish-vulkan`. The patched Android Mesa HAL selects this device before DRM enumeration and checks transport ABI version 1. The two render devices open independent sessions against the same in-process renderer. The direct endpoint sends Venus commands over private ioctls and maps renderer-owned shared blobs into the guest address space. Each submission can return a pollable sync file signaled by the native renderer.

The raw transport probe negotiates the ABI, creates a Venus context, verifies shared blob mappings, and waits for a renderer fence. It works with an AArch64 Linux build and an Android API 33 Bionic build of the same probe. An Android Vulkan loader probe also selected Apple M5 Max through the rebuilt HAL, cleared two 17 × 13 image layers on the GPU, waited on a Vulkan fence, and verified all 1,768 RGBA bytes. [Build and select the Android HAL](../android/README.md#opt-in-to-host-vulkan)

### Experimental ordinary Vulkan bridge

The [generated Vulkan discovery/resource bridge](direct-vulkan-bridge.md)
provides an opt-in AArch64 shared library built without a guest cross
compiler. It forwards a reviewed subset of Vulkan operations directly to a
native host driver and has an Android 13 Bionic linker smoke test. The
[headless GPU transfer slice](direct-vulkan-data-plane.md) additionally
validates native buffer allocation/binding, staging map/unmap, GPU fill/copy
and synchronous readback. The [offscreen draw slice](direct-vulkan-draw.md)
adds a real GPU triangle via a restricted graphics pipeline and documents
the Android loader/HAL compatibility gap. It is not an Android Vulkan HAL
or a complete driver; keep Venus for applications. A separate opt-in
[generated HAL experiment](direct-vulkan-hal.md) now demonstrates actual
stock Android loader instance and physical-device discovery; stock logical
device creation remains blocked by the mandatory core device dispatch table.
The subsequent [generated GLES core bridge](generated-gles-bridge.md)
adds embedded IA-32 and AArch64 core libraries for Native and WebGPU
ANGLE, preserving the existing platform adapters as the default.

### Wayland presentation

On macOS, `--wayland-server --venus-renderer` opens the Apple Vulkan compositor in the CLI window. Android's Podish gralloc allocates a linear Venus buffer with a PRIME descriptor. SurfaceFlinger renders the primary display into a client target. ReDroid's HWC2 service calls the Podish HWC1 bridge, which commits the target to Wayland as DMA-BUF. The host compositor waits for the acquire fence and samples the same allocation on the GPU. The HWC bridge signals Android's retire fence when Wayland releases that buffer. The startup profile uses one fixed display and supports packed RGBA, RGBX, and BGRA targets. [Build and launch the Wayland profile](../android/README.md#present-android-in-the-cli-window)

The end-to-end gate is an ARM64 APK with a small Vulkan scene that presents repeated frames and visibly responds to touch. Record the renderer, frame count, input response, cold-boot time, image size, and peak memory. Preserve that fixture when removing packages.
