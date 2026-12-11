#!/usr/bin/env bash
# Real Android Bionic dynamic-linker fixture against the native wire oracle.
# The optional split EGL adapter exercises DT_NEEDED + eglGetProcAddress.
set -euo pipefail
if [[ $# != 3 && $# != 4 ]]; then
    echo "Usage: $0 WIRE_HOST_DLL ANDROID13_ROOTFS NDK_CLANG [SPLIT_EGL_LIBRARY]" >&2
    exit 2
fi
host=$1
android=$2
cc=$3
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
root="$tmp/root"
runtime=apex/com.android.runtime
mkdir -p "$root/$runtime/bin" "$root/$runtime/lib64/bionic" "$root/system/bin" "$root/system/lib64"
cp "$android/$runtime/bin/linker64" "$root/$runtime/bin/"
cp "$android/$runtime/lib64/bionic/"*.so "$root/$runtime/lib64/bionic/"
ln -s "/$runtime/bin/linker64" "$root/system/bin/linker64"
for lib in libc libdl libm libdl_android; do
    ln -s "/$runtime/lib64/bionic/$lib.so" "$root/system/lib64/$lib.so"
done
extra=()
if [[ $# == 4 ]]; then
    mkdir -p "$root/vendor/lib64/egl"
    cp "$4" "$root/vendor/lib64/egl/libGLES_podish_webgpu.so"
    extra=(-DPODISH_GLES_SPLIT_TEST)
fi
"$cc" -O2 -Wall -Wextra -Werror "${extra[@]}" -I"$repo/graphics/guest/include" \
    "$here/generated-gles-wire-probe.c" -ldl -o "$root/probe"
"${DOTNET:-dotnet}" "$host" "$root" "$tmp/runtime"
