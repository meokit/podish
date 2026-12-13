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

## Full Stage 2 source image and physical Browser export

Use a fresh output directory and a clean pinned external checkout for the
formal product. Unlike the Stage 1 framework-only diagnostic, the complete
build must keep dexpreopt enabled. The wrapper checks the pinned patch
series, applies it, reverse-checks the critical policies and Round 2 patches, checks
`WITH_DEXPREOPT=true`, and builds both partitions together:

```bash
bash "$podish/android/build-stage2-images.sh" \
    "$build_root/source" "$build_root/redroid-patches" \
    "$build_root/stage2" "$(git -C "$podish" rev-parse HEAD)" 24
```

Record the resolved pinned `repo manifest -r`, each project revision, builder
image digest, exact Podish commit, patch hash list, and logs alongside the
output. Build from an archived, committed patch series rather than a moving
working tree. Do not deploy a Stage 1 JAR or ODEX overlay on this image.

The Podish-only `external/perfetto/0001` patch retains `traced` and its
userspace tracing service. AOSP `base_system.mk` installs `traced_probes`
and defaults `persist.traced.enable=1`; the two explicit starts in
`perfetto.rc` caused an unsupported kernel tracing service to repeatedly
abort. The patch removes those auto-starts, not the daemon binary or the
other tracing services. Its existing `disabled` flag remains in place.

Export the exact built images from a Linux environment that can mount ext4
read-only (for example a privileged export-only container). The exporter
preserves numeric ownership, file modes, symlinks, extended attributes and
SELinux/capability metadata in the source tar; keeps the raw ext4 images;
and physically trims the Browser tar before indexing, not by hiding files
with OCI whiteouts:

```bash
bash "$podish/android/export-stage2-rootfs.sh" \
    "$build_root/stage2/soong/target/product/redroid_arm64_only" \
    "$build_root/stage2-artifacts" --round2-nfc
cd "$build_root/stage2-artifacts"
sha256sum -c sha256.txt
```

The Native tar keeps WebView, SystemUI, QuickstepLauncher, fonts, core APEX
and all source-built preoptimization artifacts. The Round 2 product selects
an arm64-only WebView APK input in Soong, discarding only `lib/armeabi-v7a/`
before standard APK import, dexpreopt, alignment and signing. The build
wrapper verifies the installed APK with AOSP apksigner and zipalign. The
ReDroid prebuilt product lists omit the five physical GPU Vulkan HALs
only for `redroid_arm64_only`; software Vulkan and virtio selections
remain unchanged. After an independent source-build and runtime comparison,
the product also omits NfcNci and its exclusive installed JNI/HAL
dependencies. SecureElement, TeleService, Telecom, KeyChain, Bluetooth
APEX and the VNDK NFC ABI library remain installed. The Browser tar still uses the existing
`trim-browser-rootfs.py` profile, including whole WebView removal.
The `--round2-nfc` export option verifies the retained AArch64 WebView
JNI, absent physical Vulkan drivers, absent NfcNci and exclusive system
libraries, and retained optional services. Use `--round2` for the
core-only A/B candidate or omit the flag for a historical Stage 2 baseline. Compare the two profiles independently:

```bash
python3 "$podish/android/compare-stage2-rootfs.py" \
    /path/to/baseline/native-rootfs.tar /path/to/candidate/native-rootfs.tar
python3 "$podish/android/compare-stage2-rootfs.py" \
    /path/to/baseline/browser-rootfs.tar /path/to/candidate/browser-rootfs.tar
```

See the [Round 2 report](../docs/android13-aosp-round2-trim.md) for
the source audit and acceptance evidence. The static
verifier requires eager Zygote, no traced-probes automatic start, no radio
or Bluetooth simulator binary/stanza, retained guest input devices, and
byte-identical critical system files in both tar exports. It reports the
actual removed payload (which can differ from the old fixture's whiteout
payload) and retained file capability counts. The tarfs runtime index
represents regular files, directories and links, not Linux xattrs; the
original partition and tar artifacts retain those metadata for audit.

On the test host after checking the transferred SHA-256 manifest, index
this new physical Browser tar as a one-layer ARM64 store, with no stock
base or whiteout overlays:

```bash
python3 "$podish/android/prepare-stage2-browser-image.py" \
    /path/to/stage2-artifacts/browser-rootfs.tar /new/browser-rootfs-image
```

The index tool checks every retained file offset, size, numeric owner,
mode and symlink target against the tar. The source-built primary Zygote
already uses eager preload; the legacy `prepare-browser-zygote-image.py`
migration must **not** be applied to an already-eager Stage 2 tar. Graphics
adapter and diagnostic-only launch layers, if needed, must be identified
separately and not replace source-built framework, init, or vendor policy.

For the existing Native lifecycle runner, prepare a new fixture with the
full `native-rootfs.tar` and known matching guest graphics adapters:

```bash
python3 "$podish/android/prepare-stage2-native-fixture.py" \
    /path/to/stage2-artifacts/native-rootfs.tar /new/native-fixture \
    /path/to/graphics-fixture/services "$dotnet" "$cli"
```

The fixture adapter imports the entire source tar under the original
runner's reference, supplies the actual source-built init and boringssl rc
as required by the runner, and adds its diagnostic probe/logcat stanzas to
a *copy* of the source init rc. It mounts only the independent HWC and
Host GL adapters from the graphics fixture; it does not copy stock init,
framework preopt files, libandroid_runtime, netd, vold, gralloc, or
`gpu_config.sh` overrides. Run the unchanged Native runner on independent
fresh clones, without `--framework-overlay`, serially for ANGLE and Zink.

### Andish Native and Browser release image bundle

The historical Stage 2 export and fixture commands above are preserved.
The **release** image producer consumes the matched, checksummed
`--round2-nfc` Stage 2 export and builds two directly usable indexed image
stores. It adds the source-built guest software Wayland HWC to the physical
Native tar before indexing, then derives the Browser **webview** profile
from that same tar. This profile retains the source WebView provider,
Browser2 client, both preoptimized DEX trees and the WebView feature XML.
It still omits unnecessary apps and features and keeps the Browser low-RAM
properties. The old `lite` profile remains the default of
`trim-browser-rootfs.py` and the Stage 2 exporter for existing diagnostics.
Neither release store depends on a diagnostic overlay or a host bind mount
of the HAL or WebView.

The [Browser image boot audit](../docs/browser-android-image-boot.md)
records guest boot timings and image reduction experiments on the release profile.

On the Android build host after the pinned full Stage 2 build and
`export-stage2-rootfs.sh ... --round2-nfc`, build the HAL with an API 33
Android NDK and the *same* AOSP source headers:

```bash
bash "$podish/android/build-wayland-hwc.sh" \
    "$ANDROID_NDK" "$build_root/source" "$build_root/hwc"
revision="$(git -C "$podish" rev-parse HEAD)"
python3 "$podish/android/prepare-release-images.py" prepare \
    --stage2-dir "$build_root/stage2-artifacts" \
    --source-provenance "$build_root/stage2/source-provenance.txt" \
    --hwc-so "$build_root/hwc/hwcomposer.podish.so" \
    --expected-podish-commit "$revision" \
    --out "$build_root/andish-images"
python3 "$podish/android/prepare-release-images.py" verify \
    "$build_root/andish-images" --expected-podish-commit "$revision"
```

The artifact contract is versioned independently of the runtime's image
schema:

```text
andish-images/
  manifest.json                # schemaVersion 1, qualification, sources, image paths/digests
  sha256.txt                   # every other file in the bundle
  source-provenance.txt        # pinned Build Stage 2 receipt
  source-sha256.txt            # original export checksums
  rootfs-verification.json     # physical Native/Browser content gate
  native/
    image.json
    index-verification.json
    blobs/<blob SHA-256>.tar
    indexes/<index SHA-256>.index.json
  browser/
    image.json
    index-verification.json
    blobs/<blob SHA-256>.tar
    indexes/<index SHA-256>.index.json
```

Pass the `native/` store directory to the Native Android launcher. Deploy
the `browser/` store as one unit, with `image.json` and its relative blob
and index paths served at the same logical origin/path; the tar blob is
uncompressed so byte-range offsets stay valid. The content-addressed blob
and index names must not be changed by a packager. The manifest's
`images.native` and `images.browser` each contain the bundle-relative
`imagePath`, `blobPath`, `indexPath`, corresponding SHA-256 digests and
`blobBytes`. Consumers should run `verify` on the **whole bundle** before
selecting a store. Keep the original build logs, resolved source manifest,
patch hash list, raw partition images and APK signature/alignment
verification on the builder for source audit. They are not runtime assets.

Preparation first checks the export checksums and recomputes the matched
Round 2/NFC verification report. It also checks the build receipt's pinned
AOSP/ReDroid revisions, product, dexpreopt and Podish revision. It rejects
unexpected pre-existing HWC bytes, non-AArch64 shared objects, missing
software graphics support, missing WebView components and disabled
WebView features. Both indexes, metadata, content-addressed filenames,
and complete bundle checksums are verified before atomically publishing
to a new directory. This is an integrity/static-content gate, not a
signature or runtime attestation; use a trusted CI image builder and
require real cold boot, frame/touch and WebView tests before public
release.

A cached historical Native tar and HAL are usable for local testing only:

```bash
python3 "$podish/android/prepare-release-images.py" prepare-fixture \
    --native-tar /path/to/native-rootfs-0005.tar \
    --native-sha256 5e58e5a42c1fa471eb8d71a71387ecaf97186285d61faab8350d9f61a90b0765 \
    --hwc-so /path/to/hwcomposer.podish.so \
    --hwc-sha256 c66e2955ce7261f81877acb55e02f7534f0d8438c3f3baf70e618c26556033c9 \
    --out "$build_root/fixture-images"
python3 "$podish/android/prepare-release-images.py" verify \
    "$build_root/fixture-images" --allow-fixture
```

This creates an explicit `qualification=fixture` manifest. Default
`verify` refuses such bundles, even though they have the same store layout
and pass the static image gates. Do not pass `--allow-fixture` in a release
or deployment workflow.

### Stage 2 build evidence (2026-12-07)

The full pinned build completed successfully and the local artifact manifest
verified 20/20 files. The artifact root is
`/private/tmp/podish-aosp-stage2.LgzOBo/received/`, with
`artifacts/native-rootfs.tar` (`359acc83e6913313e98d332c467f230c59b20a35403ce0d2c74d5cc52797d0fe`)
and `artifacts/browser-rootfs.tar` (`1ffd418463afe10887b84424d8be76e6a69debd4e2978064d55d5b7844546579`).
Actual physical trimming removed 220.819 MiB of payload with no whiteouts.
The Browser hardware and separately labeled lifecycle image directories are
retained beside `received/`, with the full 19-file Browser checksum manifest.
The two full-image Native lifecycle gates passed without the Stage 1
framework overlay, including zero LMKD retry, OOM-adjust and ART checksum
mismatch messages. The separate actual-vold probe found an EBUSY bind error
and an unmountable emulated volume; S03 remains open. See the detailed
[Stage 2 acceptance report](../docs/android13-native-systemui-lifecycle.md#stage-2-complete-source-image-acceptance-2026-12-07)
for hashes, exact deployment and the positive/negative evidence. No Browser
lifecycle test was run as part of this work.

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

Boot diagnostics use the [upstream ReDroid OCI image](../tests/android/README.md#use-the-upstream-redroid-oci-image) with temporary overlays for its prebuilt binaries and init configuration. The diagnostic sets `dalvik.vm.usejit=false` and `ro.hw_timeout_multiplier=4` before Zygote starts. The Wayland diagnostic also sets `dalvik.vm.extra-opts=-Xnorelocate` for the stock ART image. The original stock diagnostic did not prove the patched source image; the Stage 2 full-image Native results and the separate unresolved vold external-storage observation are now recorded in the [Stage 2 acceptance report](../docs/android13-native-systemui-lifecycle.md#stage-2-complete-source-image-acceptance-2026-12-07). The [Android Binder smoke script](../tests/android/boot-smoke.py) exercises the runtime independently. The [Android guest plan](../docs/android13-guests.md) records the boot milestones and tracks hardware rendering, presentation, and input.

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
