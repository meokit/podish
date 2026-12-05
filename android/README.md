# Android 13 arm64 image

Podish uses ReDroid’s `redroid_arm64_only-userdebug` target on AOSP `android-13.0.0_r83`. ReDroid already provides a container root filesystem and compatibility code for a guest without kernel SELinux. The AOSP GSI target and Waydroid’s LineageOS targets would require additional work to reach the same starting point. [ReDroid build](https://github.com/remote-android/redroid-doc/tree/eba9a489990f3f558b7115f25fdc782d610ee8ad/android-builder-docker) · [AOSP GSI](https://source.android.com/docs/core/tests/vts/gsi) · [Waydroid build](https://docs.waydro.id/development/compile-waydroid-lineage-os-based-images)

The AOSP tag supplies WebView. ReDroid supplies the Android userspace adaptations, including Binder service managers that work without SELinux transaction context. Podish’s patches enable flattened APEX packages, use one mount namespace and the virtual Binder devices, and keep Android userspace logging. The build omits the radio daemon, Bluetooth simulator, and binderfs allocator. Boot skips kernel device discovery and cgroup-attached BPF accounting. The product retains the Android runtime, package installer, and the graphics and input framework needed for games. [ReDroid AOSP patches](https://github.com/remote-android/redroid-patches/tree/a5c70c0dd89c12b5027c902ab4182f31d38f3bb7)

## Sync and patch the external checkout

Run the following in Bash on an x86-64 Linux Android build host with `repo`, Git LFS, and Python 3. The same source can be compiled inside ReDroid’s builder container. Keep `build_root` outside the Podish repository. [Android build requirements](https://source.android.com/docs/setup/start/requirements) · [ReDroid builder](https://github.com/remote-android/redroid-doc/tree/eba9a489990f3f558b7115f25fdc782d610ee8ad/android-builder-docker)

```bash
podish=/absolute/path/to/x86emu-android13
build_root=/absolute/path/to/android13-build
mkdir -p "$build_root/source"
cd "$build_root/source"
repo init -u https://android.googlesource.com/platform/manifest \
    -b refs/tags/android-13.0.0_r83 --depth=1 --git-lfs
mkdir -p .repo/local_manifests
cp "$podish/android/redroid.xml" .repo/local_manifests/redroid.xml
repo sync -c

git clone https://github.com/remote-android/redroid-patches.git "$build_root/redroid-patches"
git -C "$build_root/redroid-patches" checkout --detach a5c70c0dd89c12b5027c902ab4182f31d38f3bb7

python3 "$podish/android/apply-patches.py" --check "$build_root/source" "$build_root/redroid-patches"
python3 "$podish/android/apply-patches.py" "$build_root/source" "$build_root/redroid-patches"
```

The patch tool verifies the pinned manifest and ReDroid commits, then checks the entire series in temporary Git indexes before changing source files. To apply the series a second time, start from a clean checkout at the pinned revisions.

## Build and extract

```bash
cd "$build_root/source"
source build/envsetup.sh
lunch redroid_arm64_only-userdebug
m systemimage vendorimage
```

The Linux export archives both ext4 images with numeric guest ownership and places the vendor partition at `/vendor`. Podish imports the tar into its OCI store and gives Android a writable guest overlay. [ReDroid root filesystem packaging](https://github.com/remote-android/redroid-doc/tree/eba9a489990f3f558b7115f25fdc782d610ee8ad/android-builder-docker)

```bash
(
    set -e
    product="$build_root/source/out/target/product/redroid_arm64_only"
    mount_dir=$(mktemp -d)
    cleanup() {
        for part in vendor system; do
            if mountpoint -q "$mount_dir/$part"; then
                sudo umount "$mount_dir/$part"
            fi
        done
        rmdir "$mount_dir/vendor" "$mount_dir/system" "$mount_dir"
    }
    trap cleanup EXIT
    mkdir "$mount_dir/system" "$mount_dir/vendor"
    sudo mount -o loop,ro "$product/system.img" "$mount_dir/system"
    sudo mount -o loop,ro "$product/vendor.img" "$mount_dir/vendor"
    sudo tar --numeric-owner --xattrs --exclude='./vendor' \
        -C "$mount_dir/system" -cf - . > "$build_root/rootfs.tar"
    sudo tar --numeric-owner --xattrs -C "$mount_dir" -rf "$build_root/rootfs.tar" vendor
)
```

## Attempt a boot

Run from the Podish checkout after building [`Podish.Cli` with AArch64 support](../docs/aarch64-guests.md). The command uses `JitMode=exact`, which requires building the CLI with `-p:AArch64Jit=ON`. ReDroid imports startup properties from init’s command line. `androidboot.podish=1` selects the guest’s single mount namespace and `androidboot.use_memfd=1` selects memfd for Android shared memory. The diagnostic uses a 320 × 540 display at 120 dpi and 8 fps.

```bash
cli=Podish.Cli/bin/Release/net12.0/Podish.Cli.dll
image=localhost/podish-android13:dev
dotnet "$cli" import "$build_root/rootfs.tar" "$image"
dotnet "$cli" run --rm --android-binder --network private \
    --fs-backend overlay-tmpfs --cpu-opt JitMode=exact "$image" \
    /init androidboot.hardware=redroid androidboot.podish=1 androidboot.use_memfd=1 \
    androidboot.redroid_gpu_mode=guest androidboot.redroid_width=320 \
    androidboot.redroid_height=540 androidboot.redroid_dpi=120 androidboot.redroid_fps=8
```

Boot diagnostics use the [upstream ReDroid OCI image](../tests/android/README.md#use-the-upstream-redroid-oci-image) with temporary overlays for its prebuilt binaries and init configuration. The diagnostic sets `dalvik.vm.usejit=false` and `ro.hw_timeout_multiplier=4` before Zygote starts. The Wayland diagnostic also sets `dalvik.vm.extra-opts=-Xnorelocate` for the stock ART image. This checkout’s patched source image still needs a complete build and boot test. The [Android Binder smoke script](../tests/android/boot-smoke.py) exercises the runtime independently. The [Android guest plan](../docs/android13-guests.md) records the boot milestones and tracks hardware rendering, presentation, and input.

### Opt in to host Vulkan

Build the Android API 33 HAL outside the checkout using the Android NDK, the pinned Mesa 26.2.7 source archive, Meson, Ninja, and Python with Mako. The script prints the location of the built driver.

```bash
bash android/build-venus-hal.sh "$ndk" "$mesa_archive" "$build_root"
```

Add `--venus-renderer "$renderer"` and `--volume "$hal:/vendor/lib64/hw/vulkan.podish.so:ro"` to `podish run`, where `hal` points to the built driver. Add `androidboot.podish_vulkan=1` after `/init` and retain `androidboot.redroid_gpu_mode=guest`. The ReDroid patch selects Podish when the device and HAL are available. Its normal guest-mode Vulkan selection remains available for software boots. The direct Vulkan renderer can run offscreen with these options. [Direct transport and display status](../docs/android13-guests.md#podish-vulkan-transport)

### Probe host ANGLE over WebGPU

The [ANGLE WebGPU experiment](angle-webgpu/README.md) builds pinned native host libraries and checks offscreen GLES draw and readback. It also provides a browser Android ioctl probe for a host that exposes the ANGLE WebGPU renderer.

### Present Android in the CLI window

Build the HWC bridge with the Android API 33 NDK and the Android 13 HAL headers from the external AOSP checkout.

```bash
bash android/build-wayland-hwc.sh "$ndk" "$build_root/source" "$build_root/wayland-hwc"
```

`androidboot.podish_wayland=1` selects the HWC bridge and grants the Android `graphics` group access to `/run/wayland-0`. Keep the Wayland and ReDroid display dimensions the same. [CLI Vulkan compositor](../docs/guest-vulkan-apple.md)

For hardware rendering in the guest, rebuild the macOS framework from this branch with `bash scripts/apple/prepare-venus.sh macosx`. Build the gralloc HAL using the Mesa source directory extracted by `build-venus-hal.sh`, where `hal` is the Vulkan driver path printed by that script.

```bash
bash android/build-gralloc-hal.sh "$ndk" "${hal%/*}/mesa-26.2.7" "$build_root/wayland-hwc"
```

Run the imported image on macOS with the three guest HALs and the `PodishVenus.framework` executable.

```bash
renderer="$PWD/PodishApp/artifacts/venus/vulkan/macosx/PodishVenus.framework/PodishVenus"
dotnet "$cli" run --rm --android-binder --network private \
    --fs-backend overlay-tmpfs --cpu-opt JitMode=exact \
    --wayland-server --wayland-desktop-size 320x540 --venus-renderer "$renderer" \
    --volume "$hal:/vendor/lib64/hw/vulkan.podish.so:ro" \
    --volume "$build_root/wayland-hwc/gralloc.podish.so:/vendor/lib64/hw/gralloc.podish.so:ro" \
    --volume "$build_root/wayland-hwc/hwcomposer.podish.so:/vendor/lib64/hw/hwcomposer.podish.so:ro" \
    "$image" /init androidboot.hardware=redroid androidboot.podish=1 androidboot.use_memfd=1 \
    androidboot.redroid_gpu_mode=guest androidboot.podish_vulkan=1 androidboot.podish_wayland=1 \
    androidboot.redroid_width=320 androidboot.redroid_height=540 \
    androidboot.redroid_dpi=120 androidboot.redroid_fps=8
```

`androidboot.podish_vulkan=1` selects both Podish graphics HALs when present. SurfaceFlinger renders via ANGLE on the host GPU. The composer HAL imports the client target into Wayland as a linear DMA-BUF with explicit fences. Check `RenderEngine` for the host GPU name and `PodishWaylandHwc` for `via dma-buf` in Android's logcat.

### Experimental direct Vulkan Android service profile

The separate `androidboot.podish_direct_vulkan=1` profile (patch
0010) selects the compiler-free generated `vulkan.podish-direct.so`
and independent PGR1 gralloc/HWC with the host environment
`PODISH_DIRECT_VULKAN_HAL=1`,
`PODISH_DIRECT_VULKAN_NATIVE_BUFFER=1`,
`PODISH_DIRECT_VULKAN_LIBRARY=/path/to/trusted/driver` and
`PODISH_VENUS_PROTOCOL=0`. The existing Wayland compositor package
can still be used with the protocol disabled. This does **not**
change the default Venus or WebGPU Android selection.

The real-service boot diagnostic
[`run-android-direct-boot.sh`](../tests/vulkan/run-android-direct-boot.sh)
clones a prepared stock boot fixture into a new scratch directory
and runs actual Android init, HIDL graphics allocator/mapper and a
native GPU test. Actual service-allocated color image rendering and
GPU-only Wayland presentation pass; stock SurfaceFlinger ANGLE
currently needs unsupported Vulkan capabilities, so real
ANativeWindow swapchain creation is still blocked. See
[Stage 7d results and reproduction](../docs/direct-vulkan-android-wsi.md#stage-7d-real-android-init-graphics-service-graph-and-native-window-blocker).
