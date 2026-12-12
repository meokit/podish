#!/usr/bin/env bash
# Compile a Bionic split-EGL window/fence test in a private OCI fixture.
# The Android runtime and HAL headers are read-only inputs.
set -euo pipefail
if [[ $# != 6 ]]; then
    echo "Usage: $0 CLI_DLL ANDROID13_ROOTFS NDK MESA_SOURCE GLUE_DIR NEW_SCRATCH" >&2
    exit 2
fi
cli=$(cd "$(dirname "$1")" && pwd -P)/$(basename "$1")
android=$(cd "$2" && pwd -P); ndk=$(cd "$3" && pwd -P); mesa=$(cd "$4" && pwd -P)
glue=$(cd "$5/egl" && pwd -P)
mkdir "$6"
scratch=$(cd "$6" && pwd -P); root="$scratch/root"; rt=apex/com.android.runtime
repo=$(cd "$(dirname "$0")/../.." && pwd -P)
case "$(uname -s)" in Darwin) ndk_host=darwin-x86_64 ;; Linux) ndk_host=linux-x86_64 ;; *) exit 2 ;; esac
cc="$ndk/toolchains/llvm/prebuilt/$ndk_host/bin/aarch64-linux-android33-clang"
mkdir -p "$root/$rt/bin" "$root/$rt/lib64/bionic" "$root/system/bin" "$root/system/lib64" "$root/vendor/lib64/egl"
cp "$android/$rt/bin/linker64" "$root/$rt/bin/"
cp "$android/$rt/lib64/bionic/"*.so "$root/$rt/lib64/bionic/"
ln -s "/$rt/bin/linker64" "$root/system/bin/linker64"
for lib in libc libdl libm libdl_android; do
    ln -s "/$rt/lib64/bionic/$lib.so" "$root/system/lib64/$lib.so"
done
cp "$android/system/lib64/liblog.so" "$android/system/lib64/libc++.so" "$root/system/lib64/"
cp "$glue/libGLES_podish_webgpu.so" "$root/vendor/lib64/egl/"
touch "$root/vendor/lib64/egl/libGLES_podish_thunks.so" # embedded actual ELF overmount
"$cc" -O2 -Wall -Wextra -Werror -isystem "$mesa/include/android_stub" -I"$repo/graphics/guest" \
    "$repo/tests/android/webgpu-window-smoke.c" "$repo/android/gralloc/webgpu.c" \
    "$glue/libGLES_podish_webgpu.so" "$glue/libGLES_podish_thunks.so" \
    -Wl,-rpath,/vendor/lib64/egl -llog -ldl -o "$root/init"
tar -C "$root" --format ustar -cf "$scratch/root.tar" apex system vendor init
(cd "$scratch"; "${DOTNET:-dotnet}" "$cli" --root "$scratch/.fiberpod" import "$scratch/root.tar" localhost/generated-gles-window:dev)
printf 'OCI fixture: %s\n' "$scratch/.fiberpod/oci/images/arm64@localhost_generated-gles-window_dev"
