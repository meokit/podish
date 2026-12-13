#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 1 ]]; then
    echo "Usage: $0 OUTPUT_DIRECTORY" >&2
    exit 2
fi

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd -P)"
work="$(mktemp -d "${TMPDIR:-/tmp}/andish-webgpu-hal.XXXXXXXX")"
mount_point="$work/ndk"
mounted=false
cleanup() {
    if [[ "$mounted" == true ]]; then
        hdiutil detach "$mount_point" >/dev/null || return
    fi
    rm -rf -- "$work"
}
trap cleanup EXIT

# Official pinned Android NDK r30 and Mesa 26.2.7 archives.
curl -fLsS --retry 3 https://dl.google.com/android/repository/android-ndk-r30-darwin.dmg -o "$work/ndk.dmg"
echo "48591224b6657f46eebbc9d95d4af09bbed8d107  $work/ndk.dmg" | shasum -a 1 -c -
curl -fLsS --retry 3 https://archive.mesa3d.org/mesa-26.2.7.tar.xz -o "$work/mesa.tar.xz"
echo "04294f75d22e9f61cd1e050206bc48b3d39366e788f1803a3368e3d5a872ce18  $work/mesa.tar.xz" | shasum -a 256 -c -
tar -xf "$work/mesa.tar.xz" -C "$work" mesa-26.2.7/include/android_stub

mkdir "$mount_point"
hdiutil attach -readonly -nobrowse -noautoopen -mountpoint "$mount_point" "$work/ndk.dmg"
mounted=true
compiler="$(find "$mount_point" -name aarch64-linux-android33-clang -print -quit)"
if [[ -z "$compiler" ]]; then
    echo 'Android NDK r30 is missing its API 33 AArch64 compiler.' >&2
    exit 1
fi
bash "$repo/android/build-webgpu-guest.sh" "${compiler%%/toolchains/llvm/prebuilt/*}" "$work/mesa-26.2.7" "$1"

# Build the companion HWC against the same Mesa stubs, adding Android 13's
# HWC1 interface. Bind mount it over older immutable images at boot.
headers="$work/headers/hardware/libhardware/include"
mkdir -p "$headers"
cp -R "$work/mesa-26.2.7/include/android_stub/." "$headers/"
for name in hwcomposer.h hwcomposer_defs.h; do
    curl -fLsS --retry 3 "https://raw.githubusercontent.com/aosp-mirror/platform_hardware_libhardware/android-13.0.0_r83/include/hardware/$name" -o "$headers/hardware/$name"
done
echo "e7632e93e090e3d0321315766abde924bbfd7f405471cbd188545b1a80e1298a  $headers/hardware/hwcomposer.h" | shasum -a 256 -c -
echo "231a19dc77192167118007157e83ab40f825857e7a9cee497111fb45e4b3c46e  $headers/hardware/hwcomposer_defs.h" | shasum -a 256 -c -
bash "$repo/android/build-wayland-hwc.sh" "${compiler%%/toolchains/llvm/prebuilt/*}" "$work/headers" "$1/hw"
