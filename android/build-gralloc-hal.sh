#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 3 ]]; then
    echo "Usage: $0 ANDROID_NDK MESA_26.2.7_SOURCE BUILD_ROOT" >&2
    exit 2
fi

android_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
ndk_dir="$(cd -- "$1" && pwd -P)"
mesa_dir="$(cd -- "$2" && pwd -P)"
case "$(uname -s)" in
    Darwin) ndk_host=darwin-x86_64 ;;
    Linux) ndk_host=linux-x86_64 ;;
    *) echo 'The Android NDK build requires a macOS or Linux host.' >&2; exit 2 ;;
esac

cc="$ndk_dir/toolchains/llvm/prebuilt/$ndk_host/bin/aarch64-linux-android33-clang"
headers="$mesa_dir/include/android_stub"
if [[ ! -x "$cc" || ! -f "$headers/hardware/gralloc.h" ]]; then
    echo 'Android API 33 Clang and the Mesa Android stub HAL headers are required.' >&2
    exit 2
fi

mkdir -p -- "$3"
build_dir="$(cd -- "$3" && pwd -P)"
source_dir="$(mktemp -d "$build_dir/gralloc-android.XXXXXX")"
git -C "$source_dir" apply --include='gralloc-podish/*' \
    "$android_dir/patches/vendor/redroid/0003-add-podish-linear-gralloc.patch"
git -C "$source_dir" apply "$android_dir/patches/vendor/redroid/0008-direct-vulkan-gralloc-transfer-profile.patch"
git -C "$source_dir" apply "$android_dir/patches/vendor/redroid/0009-independent-direct-gralloc-backing.patch"
"$cc" -O2 -shared -Wall -Wextra -Werror -Wl,--no-undefined \
    -Wl,-soname,gralloc.podish.so -isystem "$headers" \
    "$source_dir/gralloc-podish/gralloc.c" -lvulkan -llog \
    -o "$build_dir/gralloc.podish.so"
printf 'Android Vulkan gralloc HAL: %s\n' "$build_dir/gralloc.podish.so"
