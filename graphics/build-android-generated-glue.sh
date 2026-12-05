#!/usr/bin/env bash
# Common Bionic EGL/native-window adapter. The GLES core is compiler-free
# and replaced by the matching embedded resource at runtime.
set -euo pipefail
if [[ $# != 3 && $# != 4 ]]; then
    echo "Usage: $0 ANDROID_NDK MESA_26.2.7_SOURCE OUTPUT_DIRECTORY [HAL_SONAME]" >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
guest="$here/guest"
ndk=$(cd "$1" && pwd)
mesa=$(cd "$2" && pwd)
soname=${4:-libGLES_podish_host.so}
case "$soname" in
    libGLES_podish_host.so|libGLES_podish_webgpu.so) ;;
    *) echo "Unsupported EGL adapter SONAME" >&2; exit 2 ;;
esac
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
mkdir -p "$3/egl"
out=$(cd "$3" && pwd)
"${PYTHON:-python3}" "$here/bridge/generate.py" "$out/egl/libGLES_podish_thunks.so" --gles aarch64
"$cc" -O2 -fvisibility=hidden -fPIC -shared -Wall -Wextra -Werror -Wl,-z,defs -isystem "$headers" \
    -DPODISH_ANDROID_WINDOW=1 -I "$guest/include" \
    -Wl,-soname,"$soname" '-Wl,-rpath,$ORIGIN' \
    "$guest/egl.c" "$guest/android-window.c" "$guest/wayland.c" \
    "$out/egl/libGLES_podish_thunks.so" -ldl -o "$out/egl/$soname"
