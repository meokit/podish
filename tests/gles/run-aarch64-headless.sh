#!/usr/bin/env bash
# Real Android Bionic loader and shared EGL/GLES implementation, not a wire oracle.
set -euo pipefail
if [[ $# != 4 ]]; then
    echo "Usage: $0 CLI_DLL ANDROID13_ROOTFS NDK_CLANG GENERATED_GLUE_DIRECTORY" >&2
    exit 2
fi
cli=$1; android=$2; cc=$3; glue=$4/egl
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
root="$tmp/root"
runtime=apex/com.android.runtime
mkdir -p "$root/$runtime/bin" "$root/$runtime/lib64/bionic" "$root/system/bin" "$root/system/lib64" "$root/vendor/lib64/egl"
cp "$android/$runtime/bin/linker64" "$root/$runtime/bin/"
cp "$android/$runtime/lib64/bionic/"*.so "$root/$runtime/lib64/bionic/"
ln -s "/$runtime/bin/linker64" "$root/system/bin/linker64"
for lib in libc libdl libm libdl_android; do
    ln -s "/$runtime/lib64/bionic/$lib.so" "$root/system/lib64/$lib.so"
done
cp "$glue/libGLES_podish_host.so" "$root/vendor/lib64/egl/"
# Deliberately NOT a valid ELF: the actual core must come from the host assembly.
touch "$root/vendor/lib64/egl/libGLES_podish_thunks.so"

for probe in direct-host es3 glyph-alpha glyph-mipmap-update glyph-range-draw opaque-config; do
    "$cc" -O2 -Wall -Wextra -Werror -I"$repo/graphics/guest/include" \
        "$here/$probe.c" "$glue/libGLES_podish_host.so" "$glue/libGLES_podish_thunks.so" \
        -pthread -ldl -o "$root/$probe"
done
run=("${DOTNET:-dotnet}" "$cli" run --rm --network private --gles --rootfs "$root"
     -e LD_LIBRARY_PATH=/vendor/lib64/egl -e PODISH_EXPECT_PBUFFER_ONLY=1)
unset PODISH_KOSMICKRISP_LIBRARY
if [[ ${PODISH_HOST_GL_BACKEND:-angle} == zink ]]; then
    "${run[@]}" -e PODISH_EXPECT_RENDERER=zink -e PODISH_EXPECT_ES3=1 -- /direct-host
    "${run[@]}" -e PODISH_EXPECT_NO_TF=1 -- /es3
    "${run[@]}" -e PODISH_EXPECT_OPAQUE_PBUFFER=1 -- /opaque-config
else
    "${run[@]}" -e PODISH_EXPECT_RENDERER=ANGLE -- /direct-host
    "${run[@]}" -- /es3
    "${run[@]}" -e PODISH_EXPECT_OPAQUE_PBUFFER=0 -- /opaque-config
fi
"${run[@]}" -- /glyph-alpha
"${run[@]}" -- /glyph-mipmap-update
"${run[@]}" -- /glyph-range-draw
