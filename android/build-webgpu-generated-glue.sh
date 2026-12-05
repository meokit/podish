#!/usr/bin/env bash
# Experimental split Android HAL. Keep the legacy build unchanged; only the
# guest platform adapters need the NDK. The embedded host resource supplies
# the matching core GLES SONAME in /vendor/lib64/egl.
set -euo pipefail
if [[ $# != 3 ]]; then
    echo "Usage: $0 ANDROID_NDK MESA_26.2.7_SOURCE OUTPUT_DIRECTORY" >&2
    exit 2
fi
android_dir="$(cd "$(dirname "$0")" && pwd)"
graphics="$(cd "$android_dir/../graphics" && pwd)"
guest="$graphics/guest"
ndk="$(cd "$1" && pwd)"
mesa="$(cd "$2" && pwd)"
case "$(uname -s)" in
    Darwin) ndk_host=darwin-x86_64 ;;
    Linux) ndk_host=linux-x86_64 ;;
    *) echo 'Android NDK requires macOS or Linux.' >&2; exit 2 ;;
esac
cc="$ndk/toolchains/llvm/prebuilt/$ndk_host/bin/aarch64-linux-android33-clang"
headers="$mesa/include/android_stub"
if [[ ! -x "$cc" || ! -f "$headers/hardware/gralloc.h" || ! -f "$headers/system/window.h" ]]; then
    echo 'Android API 33 Clang and Mesa Android HAL headers required.' >&2
    exit 2
fi
mkdir -p "$3"
out="$(cd "$3" && pwd)"
mkdir -p "$out/egl" "$out/hw"
"$graphics/build-android-generated-glue.sh" "$ndk" "$mesa" "$out" libGLES_podish_webgpu.so
common=(-O2 -fvisibility=hidden -fPIC -shared -Wall -Wextra -Werror -Wl,-z,defs -isystem "$headers")
"$cc" "${common[@]}" -I "$guest" -Wl,-soname,gralloc.podish_webgpu.so \
    "$android_dir/gralloc/webgpu.c" -o "$out/hw/gralloc.podish_webgpu.so"
