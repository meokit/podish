# Android 13 on Podish

The first target is an ARM64 API 33 image that can install and launch a small APK, present frames to one display, and receive touch input. The guest boots on Podish's AArch64 Linux runtime. Its Android userspace comes from the pinned ReDroid Android 13 ARM64-only product. Keep the upstream source, Soong output, and generated images outside this repository. The [Android build directory](../android/) holds the manifest, patches, and tooling.

ReDroid supplies a container-oriented Android product and userspace changes for environments without a kernel SELinux implementation. Podish provides the guest mount layout and Binder devices. Keep init, property service, flattened APEX contents, ART, PackageManager, SurfaceFlinger, and input services. The first product omits telephony, Bluetooth, and Google services. Measure the compressed image, writable data at first boot, and RSS before trimming additional packages.

## Binder and system startup

`podish run --android-binder` enables three independent guest Binder contexts at `/dev/binder`, `/dev/hwbinder`, and `/dev/vndbinder`. Podish runs Binder entirely in the guest runtime and uses its scheduler for blocked ioctls and poll notifications. The initial ABI is ARM64 Binder protocol 8. Keep the device opt-in because regular Linux guests do not need it.

Start with the mapped transaction buffer, context-manager registration, and synchronous IPC. Then verify reference transfer, service registration and lookup, one-way calls, death notifications, and file descriptor delivery. Use the [Linux Binder UAPI](https://android.googlesource.com/kernel/common/+/c979eb9d818015d7f21188d2a472b8a33cdec016/include/uapi/linux/android/binder.h) for layouts and command numbers. The first Android image uses direct device nodes and a single mount layout. Binderfs, SELinux kernel policy, and the full namespace API are outside the initial scope.

Use the [Android shell smoke test](../tests/android/boot-smoke.py) to verify the Bionic linker and ARM64 guest loader with a prepared image. The next gate starts the real Android service manager and uses a second process to register and look up a service. After that, verify init properties, APEX lookup, zygote, system_server, and APK installation in that order.

## Graphics and input

The [Apple Venus integration](guest-vulkan-apple.md) provides the native renderer, virtio-gpu render node at `/dev/dri/renderD129`, DMA-BUF backing, and sync-file fences. On Apple hosts, supply the framework executable to `podish run --venus-renderer /path/to/PodishVenus.framework/PodishVenus` to test it independently of the Debian desktop app. The Android guest requires an ARM64 Bionic Mesa Venus Vulkan HAL. Start by enumerating a physical device and submitting a headless Vulkan workload.

To verify the render node on macOS, build the framework with `bash scripts/apple/prepare-venus.sh macosx` and run the probe below. It checks device discovery and the Venus capset. The ARM64 probe places the ioctl argument and its embedded pointers above 4 GiB.

```sh
rootfs=$(mktemp -d)
zig cc -target aarch64-linux-musl -static -O2 tests/vulkan/venus-uapi-probe.c -o "$rootfs/probe"
renderer="$PWD/PodishApp/artifacts/venus/vulkan/macosx/PodishVenus.framework/PodishVenus"
dotnet Podish.Cli/bin/Debug/net11.0/Podish.Cli.dll run --rm --rootfs "$rootfs" \
    --venus-renderer "$renderer" /probe
```

For presentation, wire Android's gralloc and composer HAL to the virtual DRM/KMS device. Verify whether the HAL can import an allocation from the Venus render node into the KMS card and honor its acquire and release fences. Both userspace HAL code and cross-device buffer ownership need verification. Start with one linear format, one primary plane, and one fixed display mode. Use Podish evdev for touch and keyboard. Android's Vulkan loader and SurfaceFlinger use the Android HALs. See [Mesa's Android build guide](https://docs.mesa3d.org/android.html) and the [Android composer HAL documentation](https://source.android.com/docs/core/graphics/aidl-hwc).

The end-to-end gate is an ARM64 APK with a small Vulkan scene that presents repeated frames and visibly responds to touch. Record the renderer, frame count, input response, cold-boot time, image size, and peak memory. Preserve that fixture when removing packages.
