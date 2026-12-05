#!/usr/bin/env bash
# Android 13 Bionic linker + real host Vulkan driver. A compiler is used only
# for this independent guest test, never for the generated bridge itself.
set -euo pipefail
if [[ $# != 4 ]]; then
    echo "Usage: $0 PODISH_CLI_DLL ANDROID13_ROOTFS HOST_VULKAN_LIBRARY VULKAN_HEADERS_INCLUDE_DIR" >&2
    exit 2
fi
cli=$1
android=$2
driver=$3
headers=$4
here="$(cd "$(dirname "$0")" && pwd)"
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
run_extra=()
probe=direct-discovery-probe.c
if [[ ${PODISH_VK_NATIVE_BUFFER:-0} == 1 ]]; then
    probe=direct-native-buffer-probe.c
    export PODISH_DIRECT_VULKAN_HAL=1 PODISH_DIRECT_VULKAN_NATIVE_BUFFER=1
    if [[ ${PODISH_VK_LEGACY_BACKING:-0} == 1 ]]; then
        extra+=(-DPODISH_VK_LEGACY_BACKING)
        run_extra=(--venus-renderer "${PODISH_VK_VENUS_RENDERER:?legacy renderer}")
    else
        export PODISH_VENUS_PROTOCOL=0
    fi
elif [[ ${PODISH_VK_HAL_MODULE:-0} == 1 ]]; then
    probe=direct-hal-probe.c
    export PODISH_DIRECT_VULKAN_HAL=1
elif [[ ${PODISH_VK_SHADER_DISABLED:-0} == 1 ]]; then
    extra+=(-DPODISH_VK_IMAGE -DPODISH_VK_DRAW -DPODISH_VK_SHADER_DISABLED)
    probe=direct-data-plane-probe.c
elif [[ ${PODISH_VK_DRAW:-0} == 1 ]]; then
    extra+=(-DPODISH_VK_IMAGE -DPODISH_VK_DRAW)
    probe=direct-data-plane-probe.c
elif [[ ${PODISH_VK_IMAGE:-0} == 1 ]]; then
    extra+=(-DPODISH_VK_IMAGE)
    probe=direct-data-plane-probe.c
fi
if [[ ${PODISH_VK_COMPUTE:-0} == 1 ]]; then
    extra+=(-DPODISH_VK_COMPUTE)
    probe=direct-data-plane-probe.c
fi
if [[ ${PODISH_VK_SYNC:-0} == 1 ]]; then
    extra+=(-DPODISH_VK_SYNC)
    probe=direct-data-plane-probe.c
fi
if [[ ${PODISH_VK_DATA_PLANE:-0} == 1 ]]; then
    probe=direct-data-plane-probe.c
fi
if [[ ${PODISH_VK_HAL_WRAPPERS:-0} == 1 ]]; then
    extra+=(-DPODISH_VK_HAL_WRAPPERS)
    export PODISH_DIRECT_VULKAN_HAL=1
fi
if [[ ${PODISH_VK_PREFER_NONCOHERENT:-0} == 1 ]]; then
    extra+=(-DPODISH_VK_PREFER_NONCOHERENT)
fi
if [[ ${PODISH_VK_SMP:-0} == 1 ]]; then
    extra+=(-DPODISH_VK_SMP -mno-outline-atomics)
    run_extra+=(--vcpus 4)
fi
cat > "$tmp/start.S" <<'ASM'
.text
.globl _start
.type _start,%function
_start:
    bl main
    mov x8,#93
    svc #0
ASM
"${CLANG:-clang}" --target=aarch64-linux-android33 -ffreestanding -fPIE -O2 -Wall -Wextra -Werror \
    -nostdlib -fuse-ld=lld "${extra[@]}" -I"$headers" -Wl,--dynamic-linker=/system/bin/linker64 \
    -Wl,-e,_start -pie "$tmp/start.S" "$here/$probe" \
    "$root/$runtime/lib64/bionic/libdl.so" "$root/$runtime/lib64/bionic/libc.so" -o "$root/probe"
PODISH_DIRECT_VULKAN_LIBRARY="$driver" "${DOTNET:-dotnet}" "$cli" run --rm --network private \
    "${run_extra[@]}" --rootfs "$root" -- /probe
