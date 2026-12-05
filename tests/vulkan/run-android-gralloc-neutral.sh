#!/usr/bin/env bash
set -euo pipefail
if [[ $# != 4 ]]; then
    echo "Usage: $0 CLI_DLL ANDROID_ROOTFS GRALLOC_LIBRARY ANDROID_STUB_HEADERS" >&2
    exit 2
fi
cli=$1 android=$2 gralloc=$3 headers=$4
here="$(cd "$(dirname "$0")" && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
root="$tmp/root"
runtime=apex/com.android.runtime
mkdir -p "$root/$runtime/bin" "$root/$runtime/lib64/bionic" "$root/system/bin" "$root/system/lib64" "$root/vendor/lib64/hw"
cp "$android/$runtime/bin/linker64" "$root/$runtime/bin/"
cp "$android/$runtime/lib64/bionic/"*.so "$root/$runtime/lib64/bionic/"
ln -s "/$runtime/bin/linker64" "$root/system/bin/linker64"
for lib in libc libdl libm libdl_android; do ln -s "/$runtime/lib64/bionic/$lib.so" "$root/system/lib64/$lib.so"; done
cp "$gralloc" "$root/vendor/lib64/hw/gralloc.podish.so"
# libvulkan intentionally absent. The guest probe asserts dlopen fails.
cat > "$tmp/start.S" <<'ASM'
.text
.globl _start
.type _start,%function
_start:
    bl main
    mov x8,#93
    svc #0
ASM
"${CLANG:-clang}" --target=aarch64-linux-android33 -ffreestanding -fPIE -O2 -Wall -Wextra -Werror -nostdlib -fuse-ld=lld     -isystem "$headers" -Wl,--dynamic-linker=/system/bin/linker64 -Wl,-e,_start -pie "$tmp/start.S"     "$here/android-gralloc-neutral-probe.c" "$root/$runtime/lib64/bionic/libdl.so" "$root/$runtime/lib64/bionic/libc.so" -o "$root/probe"
env -u PODISH_KOSMICKRISP_LIBRARY -u PODISH_DIRECT_VULKAN_HAL -u PODISH_DIRECT_VULKAN_NATIVE_BUFFER     PODISH_SHARED_GPU=1 "${DOTNET:-dotnet}" "$cli" run --rm --network private --rootfs "$root" -- /probe
