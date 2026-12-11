#!/usr/bin/env bash
# Build complete, matching system/vendor images in a fresh output directory.
set -eo pipefail
if [[ $# != 5 ]]; then
    echo "Usage: $0 <clean-source> <redroid-patches> <new-output> <podish-commit> <jobs>" >&2
    exit 2
fi
[[ $(uname -s):$(uname -m) == Linux:x86_64 ]]
script_dir=$(cd "$(dirname "$0")" && pwd)
source_dir=$(cd "$1" && pwd)
redroid=$(cd "$2" && pwd)
output=$(realpath -m "$3")
[[ ! -e "$output" ]] || { echo "Output already exists" >&2; exit 1; }
[[ $4 =~ ^[0-9a-f]{40}$ && $5 =~ ^[1-9][0-9]*$ ]]
mkdir -p "$output"
printf '%s\n' "$4" > "$output/podish-commit.txt"
(
    cd "$script_dir"
    find -L patches -name '*.patch' -type f -print0 | sort -z | xargs -0 sha256sum
    cd "$redroid"
    find -L android-13.0.0_r83 -name '*.patch' -type f -print0 | sort -z | xargs -0 sha256sum
) > "$output/patch-sha256.txt"
python3 "$script_dir/apply-patches.py" --check "$source_dir" "$redroid" 2>&1 | tee "$output/patch-check.log"
python3 "$script_dir/apply-patches.py" "$source_dir" "$redroid" 2>&1 | tee "$output/patch-apply.log"
(
    for patch in \
        frameworks/base/0003-skip-unavailable-lmkd-on-podish.patch \
        frameworks/base/0004-require-real-seccomp-on-podish.patch \
        frameworks/base/0005-install-child-zygote-identity-filter-early.patch \
        packages/modules/Connectivity/0001-report-unavailable-traffic-stats.patch \
        system/core/0006-skip-lmkd-on-podish.patch \
        system/vold/0002-bind-podish-app-specific-external-storage.patch \
        device/redroid/0001-configure-arm64-image.patch \
        external/perfetto/0001-omit-traced-probes-autostart.patch \
        device/redroid-prebuilts/0001-omit-physical-vulkan-drivers.patch \
        build/make/0001-omit-nfc-app-on-arm64-only.patch \
        external/chromium-webview/0001-strip-unused-arm32-jni-before-signing.patch; do
        git -C "$source_dir/$(dirname "$patch")" apply --reverse --check "$script_dir/patches/$patch"
        printf 'Verified %s\n' "$patch"
    done
    grep -F 'boolean enableLazyPreload = false;' "$source_dir/frameworks/base/core/java/com/android/internal/os/ZygoteInit.java"
    if grep -Eq '^[[:space:]]*start traced_probes[[:space:]]*$' "$source_dir/external/perfetto/perfetto.rc"; then
        echo 'Unexpected traced_probes auto-start' >&2; exit 1
    fi
) 2>&1 | tee "$output/patch-verify.log"
{
    printf 'podish_commit=%s\n' "$4"
    printf 'aosp_manifest=%s\n' "$(git -C "$source_dir/.repo/manifests" rev-parse HEAD)"
    printf 'redroid_patches=%s\n' "$(git -C "$redroid" rev-parse HEAD)"
    printf 'product=redroid_arm64_only-userdebug\nmodules=systemimage vendorimage\n'
} > "$output/source-provenance.txt"
(
    cd "$source_dir"
    export OUT_DIR="$output/soong"
    unset WITH_DEXPREOPT
    source build/envsetup.sh
    lunch redroid_arm64_only-userdebug
    printf 'WITH_DEXPREOPT=%s\n' "$(get_build_var WITH_DEXPREOPT)" | tee -a "$output/source-provenance.txt"
    [[ $(get_build_var WITH_DEXPREOPT) == true ]] || { echo 'Dexpreopt is not enabled' >&2; exit 1; }
    m -j"$5" systemimage vendorimage
) 2>&1 | tee "$output/build.log"
product="$output/soong/target/product/redroid_arm64_only"
test -s "$product/system.img"
test -s "$product/vendor.img"
for suffix in art odex vdex; do
    test -s "$product/system/framework/oat/arm64/services.$suffix"
done
printf 'Full source build complete\n'

# Validate the installed (signed) APK, not the unsigned genrule intermediate.
apk="$product/system/product/app/webview/webview.apk"
(
    cd "$source_dir"
    prebuilts/jdk/jdk11/linux-x86/bin/java -jar prebuilts/sdk/tools/linux/lib/apksigner.jar \
        verify --verbose --print-certs "$apk"
    "$output/soong/host/linux-x86/bin/zipalign" -c -p 4 "$apk"
    printf 'WebView zipalign PASS\n'
) 2>&1 | tee "$output/webview-apk-verification.log"
