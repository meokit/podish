#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 3 && ( $# != 4 || "$4" != --smoke ) ]]; then
    echo "Usage: $0 ANDROID_NDK MESA_26.2.7_SOURCE OUTPUT_DIRECTORY [--smoke]" >&2
    exit 2
fi

android_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
guest="$(cd -- "$android_dir/../graphics/guest" && pwd -P)"
ndk_dir="$(cd -- "$1" && pwd -P)"
mesa_dir="$(cd -- "$2" && pwd -P)"
case "$(uname -s)" in
    Darwin) ndk_host=darwin-x86_64 ;;
    Linux) ndk_host=linux-x86_64 ;;
    *) echo 'The Android NDK build requires a macOS or Linux host.' >&2; exit 2 ;;
esac

cc="$ndk_dir/toolchains/llvm/prebuilt/$ndk_host/bin/aarch64-linux-android33-clang"
headers="$mesa_dir/include/android_stub"
if [[ ! -x "$cc" || ! -f "$headers/hardware/gralloc.h" || ! -f "$headers/system/window.h" ]]; then
    echo 'Android API 33 Clang and the Mesa Android HAL headers are required.' >&2
    exit 2
fi

mkdir -p -- "$3"
out="$(cd -- "$3" && pwd -P)"
mkdir -p -- "$out/egl" "$out/hw"
common=(-O2 -fvisibility=hidden -fPIC -shared -Wall -Wextra -Werror -Wl,-z,defs -isystem "$headers")
sources=("$guest/egl.c" "$guest/android-window.c" "$guest/wayland.c" "$guest/transport.c" "$guest/gles.generated.c")
"$cc" "${common[@]}" -I "$guest" -Wl,-soname,gralloc.podish_webgpu.so \
    "$android_dir/gralloc/webgpu.c" -o "$out/hw/gralloc.podish_webgpu.so"
"$cc" "${common[@]}" -DPODISH_ANDROID_WINDOW=1 -I "$guest/include" -Wl,-soname,libGLES_podish_webgpu.so \
    "${sources[@]}" -ldl -o "$out/egl/libGLES_podish_webgpu.so"
if [[ ${4:-} == --smoke ]]; then
    for smoke in webgpu-window-smoke webgpu-bitmap-smoke webgpu-glyph-smoke webgpu-buffer-map-smoke; do
        "$cc" -O2 -static -Wall -Wextra -Werror -DPODISH_ANDROID_WINDOW=1 -isystem "$headers" \
            -I "$guest" -I "$guest/include" "$android_dir/../tests/android/$smoke.c" \
            "${sources[@]}" "$android_dir/gralloc/webgpu.c" -ldl -o "$out/$smoke"
    done
fi
