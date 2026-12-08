#!/usr/bin/env bash
# Native AArch64 Bionic/proper GLES shared-library path, fixed host selected
# by the caller's PODISH_HOST_GL_BACKEND and host-library environment.
set -euo pipefail
if [[ $# != 6 ]]; then
    echo "usage: $0 CLI_DLL ANDROID_ROOT NDK_CC GENERATED_GLUE_DIR REFERENCE_DIR NEW_SCRATCH" >&2
    exit 2
fi
cli=$1; android=$2; cc=$3; glue=$4/egl; reference=$5; scratch=$6
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../../.." && pwd)
mkdir "$scratch"
root="$scratch/root"
runtime=apex/com.android.runtime
mkdir -p "$root/$runtime/bin" "$root/$runtime/lib64/bionic" "$root/system/bin" "$root/system/lib64" "$root/vendor/lib64/egl"
cp "$android/$runtime/bin/linker64" "$root/$runtime/bin/"
cp "$android/$runtime/lib64/bionic/"*.so "$root/$runtime/lib64/bionic/"
ln -s "/$runtime/bin/linker64" "$root/system/bin/linker64"
for lib in libc libdl libm libdl_android; do
    ln -s "/$runtime/lib64/bionic/$lib.so" "$root/system/lib64/$lib.so"
done
cp "$glue/libGLES_podish_host.so" "$root/vendor/lib64/egl/"
touch "$root/vendor/lib64/egl/libGLES_podish_thunks.so"
"$cc" -O2 -Wall -Wextra -Werror -DASTC_REFERENCE -I"$reference" -I"$repo/graphics/guest/include" \
    "$here/native-astc.c" "$glue/libGLES_podish_host.so" "$glue/libGLES_podish_thunks.so" \
    -pthread -ldl -lm -o "$root/astc"
unset PODISH_KOSMICKRISP_LIBRARY
"${DOTNET:-dotnet}" "$cli" run --rm --network private --gles --rootfs "$root" \
    -e LD_LIBRARY_PATH=/vendor/lib64/egl -e PODISH_EXPECT_PBUFFER_ONLY=1 \
    -e PODISH_ASTC_EXPECT_UNSUPPORTED="${PODISH_ASTC_EXPECT_UNSUPPORTED:-0}" -- /astc
