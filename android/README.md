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

## LMKD is intentionally disabled in Podish Android

The source-built Podish Android product does **not** run Android's low-memory
killer daemon (LMKD). Keep the product's existing emulator memory/quota
behavior; do not enable the stock critical LMKD service, add unsupported
kernel pressure/OOM-management dependencies merely to run it, or fabricate
its reserved socket, protocol responses, or kill statistics. The two
existing source patches implement complementary parts of this contract
when `ro.boot.podish=1` is inherited from `androidboot.podish=1`:

- [system/core/0006](patches/system/core/0006-skip-lmkd-on-podish.patch)
  rejects init service starts for the LMKD executable, including the
  stock rc's init-managed reinitialization command, and omits init's
  LMKD registration/unregistration in the Podish service lifecycle.
  The compiled module is `init_second_stage` (installed as
  `/system/bin/init`; the `init` phony target requires it).
- [frameworks/base/0003](patches/frameworks/base/0003-skip-unavailable-lmkd-on-podish.patch)
  makes ProcessList fail unavailable LMKD operations immediately and
  skip LMKD reconnect processing. The compiled module is `services`
  (installed as `/system/framework/services.jar`). This is not a
  synthetic success or an alternative low-memory-killer implementation.

Both patched binaries must be actually built and deployed in the formal
source-built rootfs. Repository source patches alone do not prove that
an older stock-derived fixture contains the new code. For example, the
eager-Zygote P01/P03 fixture has `disabled` on the LMKD init service and
no explicit `start lmkd` in its effective init.rc, but retains stock rc
reinit/property triggers. Its three measured Browser runs showed no
daemon/reinit startup; the effective init executable lacks the source
guard's diagnostic string. See the
[read-only fixture audit](../docs/android13-browser-platform-lifecycle-p0.md#lmkd-architecture-and-fixture-audit).
This is evidence of disabled startup in those runs, not proof of the
source-built guard or of all possible later property-trigger behavior.
Future source-built verification should read `getprop ro.boot.podish`
and `getprop init.svc.lmkd`, and inspect the actual daemon/process and
init logs, OOM-adjust latency, and absence of LMKD reconnect storms
without starting LMKD or writing its properties for the test.

For a future authorized build with a suitable local x86-64 Linux Android
build environment and the already-synced pinned source, the smallest
credible module set is `m init_second_stage` and
`m WITH_DEXPREOPT=false services` in separate clean output directories.
The framework-only experiment below isolates the missing ProcessList
artifact on the existing disabled-startup fixture; it does not replace
the formal two-module deployment requirement. Keep executable/JAR,
bootclasspath and dependent libraries compatible; rebuild the full
pinned system/vendor images if the narrow overlays cannot meet that
requirement. Do not patch ODEX/DEX binaries or substitute an
unverified old modified ODEX for source-built artifacts. Remote
build/provisioning is not authorized for the current P03 follow-up.

## Smaller framework-only diagnostic build

For a controlled experiment against a prepared stock-derived ARM64 Browser
image, the existing `0003-skip-unavailable-lmkd-on-podish.patch` must actually
be compiled into Android framework code. Run on the **same pinned external
Android source tree** after the sync and patch instructions above, on a
suitable local Linux x86-64 Android build environment, when available:

```bash
bash "$podish/android/build-framework-lmkd-overlay.sh" \
    "$build_root/source" "$build_root/redroid-patches" "$build_root/lmkd-framework"
# On the Browser test host, after copying framework-overlay.tar from the builder:
python3 "$podish/android/append-framework-overlay.py" \
    /path/to/prepared/lean.json /path/to/framework-overlay.tar /new/framework-image
```

This runs Soong for the `services` module only with dexpreopt disabled in
a separate output directory; it rejects a dex-stripped JAR. The helper
requires both the init-side and framework-side LMKD bypass patches to
be present and records their hashes and project revisions in
`source-provenance.txt` beside the build log and artifact hashes. The new
OCI/tarfs layer contains the real source-built services.jar and whiteouts
for the stock `services.art`, ODEX, VDEX and old profile files. The stock
image and its layers remain unchanged. Use a **fresh guest** (no old
data/dalvik cache), serve the new store's `image.json` with its linked
base blobs and indexes, and retain the build hash and boot log. The
source checkout has the entire pinned patch series, including other
framework patches, so this is a framework comparison, not an isolated
LMKD-only benchmark. Matching the stock image's boot classpath and
system-server dependencies still requires actual boot validation;
fall back to the full source-image build below if the artifacts are
incompatible. The build and guest overlay have not yet been validated
end to end; on the current macOS ARM64 host no suitable AOSP build tree
or source-built framework was available. The packaging test is
`python3 tests/android/test_framework_overlay.py` and does not build or
run Android.

## Migrate legacy Browser Zygote init overlays

Stock Android 13 registers the AndroidKeyStore JCA provider in the Zygote
preload step, before forking system_server and apps. An older Browser
optimization forced lazy preload using an Android source patch (now
removed) or a stock-derived indexed-image init rc overlay. The latter
contains an explicit `--enable-lazy-preload` argument. It skips provider
registration when the primary Zygote starts forking without preloading.
Keep the standard eager path; do not suppress KeyChain service failures.

For an existing **stock-derived** indexed Browser image with that exact
legacy init command, prepare a new immutable-layer store using:

```sh
python3 android/prepare-browser-zygote-image.py \
    --base-image /path/to/prepared/image.json \
    --out /new/external/eager-zygote-image
```

The script replaces only that command argument, verifies the indexed
file metadata, preserves guest file mode and ownership, and records the
source and added blob identities, rc hashes and old/new manifest hashes
in `manifest.json`. Serve the new `image/image.json` and boot a fresh
guest. Images compiled with the removed source patch require a rebuilt
framework/rootfs instead; changing init rc alone does not undo the
source-level default. Neither migration changes credential policy.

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

### Opt in to direct host Vulkan (experimental)

The default guest-mode software Vulkan/ANGLE selection and the explicit
WebGPU profile remain available. The independent native Vulkan path
requires explicit selection and currently validates headless GPU work
and shared color-buffer presentation, not full SurfaceFlinger swapchains.

Generate the AArch64 Android HAL using Python's standard library only:

```sh
python3 graphics/bridge/generate.py "$build_root/vulkan.podish-direct.so" --hal
```

Build the actual gralloc and HWC modules with the API 33 NDK and existing
pinned Mesa Android stub/AOSP headers:

```sh
bash android/build-gralloc-hal.sh "$ndk" "$mesa_source" "$build_root/wayland-hwc"
bash android/build-wayland-hwc.sh "$ndk" "$build_root/source" "$build_root/wayland-hwc"
bash scripts/apple/prepare-compositor.sh macosx
```

Run an isolated boot trial with independent host driver and compositor:

```sh
out="$PWD/PodishApp/artifacts/vulkan/vulkan/macosx"
export PODISH_KOSMICKRISP_LIBRARY="$out/PodishKosmicKrisp.framework/PodishKosmicKrisp"
export PODISH_DIRECT_VULKAN_HAL=1 PODISH_DIRECT_VULKAN_NATIVE_BUFFER=1
export PODISH_DIRECT_VULKAN_SPIRV_TOOLS_LIBRARY=/path/to/trusted/libSPIRV-Tools-shared.dylib
dotnet "$cli" run --rm --android-binder --network private \
    --fs-backend overlay-tmpfs --cpu-opt JitMode=exact \
    --wayland-server --wayland-desktop-size 320x540 \
    --compositor "$out/PodishCompositor.framework/PodishCompositor" \
    --volume "$build_root/vulkan.podish-direct.so:/vendor/lib64/hw/vulkan.podish-direct.so:ro" \
    --volume "$build_root/wayland-hwc/gralloc.podish.so:/vendor/lib64/hw/gralloc.podish.so:ro" \
    --volume "$build_root/wayland-hwc/hwcomposer.podish.so:/vendor/lib64/hw/hwcomposer.podish.so:ro" \
    "$image" /init androidboot.hardware=redroid androidboot.podish=1 androidboot.use_memfd=1 \
    androidboot.redroid_gpu_mode=guest androidboot.podish_direct_vulkan=1 androidboot.podish_wayland=1 \
    androidboot.redroid_width=320 androidboot.redroid_height=540 \
    androidboot.redroid_dpi=120 androidboot.redroid_fps=8
```

The explicit direct profile fails if required devices or HALs are absent.
The actual generated HAL uses `/dev/podish-vulkan-direct`; gralloc and
HWC allocate/transfer independent PGR1 through `/dev/podish-gpu`. The allocator and HWC use the same
[backend-neutral PGR1 layout](../docs/pgr1-linear-layout.md) for native GL
and Vulkan, without a guest Vulkan layout device. The
shared backing contract enforces actual GPU consumer retirement before
the next producer write. The direct HWC path has no CPU pixel fallback.
The default software boot and explicit WebGPU profile do not use this path.

The [real Android service fixture](../tests/vulkan/run-android-direct-boot.sh)
clones a prepared stock boot environment and runs actual Android init,
Binder/HIDL allocator/mapper and native GPU tests. Actual service-allocated
GPU draw, mapper readback and three-frame Wayland presentation pass.
Stock ANGLE needs additional capabilities (first observed:
`VK_KHR_maintenance1`); real SurfaceFlinger initialization and public
ANativeWindow swapchain remain blocked. See
[verification and reproduction](../docs/direct-vulkan-android-wsi.md).

### Probe host ANGLE over WebGPU

The [ANGLE WebGPU experiment](angle-webgpu/README.md) builds pinned
native host libraries and checks offscreen GLES draw and readback.
It provides the browser Android ioctl probe independently of host Vulkan.
