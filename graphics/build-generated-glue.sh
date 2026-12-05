#!/usr/bin/env bash
# Optional IA-32 guest-only EGL/Wayland/GBM adapters. The GLES core itself is
# generated without a compiler and supplied by the host assembly at runtime.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out=${1:-"$here/../artifacts/podish-gles/generated-guest"}
mkdir -p "$out"
out="$(cd "$out" && pwd)"
"${PYTHON:-python3}" "$here/bridge/generate.py" "$out/libGLESv2.so.2" --gles i386
cd "$here/guest"
cc=("${ZIG:-zig}" cc -target "${PODISH_I386_GLIBC_TARGET:-x86-linux-gnu.2.11}" -O2 -std=gnu11 -Wall -Wextra
    -fPIC -fvisibility=hidden -shared -Wl,-z,defs -I include)
"${cc[@]}" -Wl,-soname,libEGL.so.1,-z,nodelete egl.c wayland.c "$out/libGLESv2.so.2" -ldl -pthread -o "$out/libEGL.so.1"
"${cc[@]}" -Wl,-soname,libgbm.so.1 gbm.c -pthread -o "$out/libgbm.so.1"
ln -sf libGLESv2.so.2 "$out/libGLESv2.so"
ln -sf libEGL.so.1 "$out/libEGL.so"
ln -sf libgbm.so.1 "$out/libgbm.so"
