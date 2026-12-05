#!/usr/bin/env bash
# Actual existing Android HWC Wayland client + GPU producer; NDK used for
# independent integration probe only, not generated HAL or production glue.
set -euo pipefail
if [[ $# != 5 ]]; then
    echo "Usage: $0 CLI_DLL ANDROID13_ROOTFS DIRECT_DRIVER VENUS_COMPOSITOR NDK_CLANG" >&2
    exit 2
fi
cli=$1; android=$2; driver=$3; renderer=$4; cc=$5
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
root="$tmp/root"
runtime=apex/com.android.runtime
mkdir -p "$root/$runtime/bin" "$root/$runtime/lib64/bionic" "$root/system/bin" "$root/system/lib64" "$root/run"
cp "$android/$runtime/bin/linker64" "$root/$runtime/bin/"
cp "$android/$runtime/lib64/bionic/"*.so "$root/$runtime/lib64/bionic/"
ln -s "/$runtime/bin/linker64" "$root/system/bin/linker64"
for lib in libc libdl libm libdl_android; do
    ln -s "/$runtime/lib64/bionic/$lib.so" "$root/system/lib64/$lib.so"
done
cp "$android/system/lib64/liblog.so" "$android/system/lib64/libc++.so" "$root/system/lib64/"
"$cc" -O2 -Wall -Wextra -Werror -DPODISH_VK_NATIVE_BUFFER_PRESENT \
    -I"$repo/android/hwc" "$here/direct-native-buffer-probe.c" "$repo/android/hwc/wayland.c" -llog -ldl -o "$root/probe"
extra=()
if [[ -n "${PODISH_VK_PRESENT_LOG:-}" ]]; then
    extra+=(--log-file "$PODISH_VK_PRESENT_LOG")
fi
PODISH_VENUS_PROTOCOL=0 PODISH_DIRECT_VULKAN_HAL=1 PODISH_DIRECT_VULKAN_NATIVE_BUFFER=1 PODISH_DIRECT_VULKAN_LIBRARY="$driver" \
    "${DOTNET:-dotnet}" "$cli" run --rm --network private --wayland-server --wayland-desktop-size 160x160 \
    --venus-renderer "$renderer" --log-level debug "${extra[@]}" --rootfs "$root" -- /probe
