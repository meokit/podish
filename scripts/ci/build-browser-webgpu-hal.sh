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
