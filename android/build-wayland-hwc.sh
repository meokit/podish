#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 3 ]]; then
    echo "Usage: $0 ANDROID_NDK AOSP_SOURCE BUILD_ROOT" >&2
    exit 2
fi

android_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
ndk_dir="$(cd -- "$1" && pwd -P)"
aosp_dir="$(cd -- "$2" && pwd -P)"
case "$(uname -s)" in
    Darwin) ndk_host=darwin-x86_64 ;;
    Linux) ndk_host=linux-x86_64 ;;
    *) echo 'The Android NDK build requires a macOS or Linux host.' >&2; exit 2 ;;
esac
cc="$ndk_dir/toolchains/llvm/prebuilt/$ndk_host/bin/aarch64-linux-android33-clang"
if [[ ! -x "$cc" || ! -f "$aosp_dir/hardware/libhardware/include/hardware/hwcomposer.h" ]]; then
    echo 'Android API 33 Clang and Android 13 AOSP HAL headers are required.' >&2
    exit 2
fi

mkdir -p -- "$3"
build_dir="$(cd -- "$3" && pwd -P)"
"$cc" -O2 -Wall -Wextra -Werror -fPIC -fvisibility=hidden -shared \
    -Wl,-soname,hwcomposer.podish.so \
    -isystem "$aosp_dir/hardware/libhardware/include" \
    -isystem "$aosp_dir/system/core/libcutils/include" \
    -isystem "$aosp_dir/system/core/libsystem/include" \
    -I "$android_dir/../graphics/guest" \
    "$android_dir/hwc/hwcomposer.c" "$android_dir/hwc/wayland.c" "$android_dir/hwc/vsync.c" \
    -llog -ldl -o "$build_dir/hwcomposer.podish.so"
printf 'Android Wayland HWC: %s\n' "$build_dir/hwcomposer.podish.so"
