#!/usr/bin/env bash
# Android 13 Bionic linker + real host Vulkan driver. A compiler is used only
# for this independent guest test, never for the generated bridge itself.
set -euo pipefail
if [[ $# != 4 ]]; then
    echo "Usage: $0 PODISH_CLI_DLL ANDROID13_ROOTFS KOSMICKRISP_LIBRARY VULKAN_HEADERS_INCLUDE_DIR" >&2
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
if [[ ${PODISH_VK_PROMOTED:-0} == 1 ]]; then
    probe=direct-promoted-probe.c
    if [[ ${PODISH_VK_STOCK_DRAW:-0} == 1 ]]; then extra+=(-DPODISH_VK_STOCK_DRAW); fi
fi
if [[ ${PODISH_VK_MULTI_RANGE:-0} == 1 || ${PODISH_VK_MULTI_RANGE_DIRECT:-0} == 1 ]]; then
    probe=direct-multi-range-probe.c
fi
if [[ ${PODISH_VK_MULTI_RANGE_DIRECT:-0} == 1 ]]; then
    extra+=(-DPODISH_MULTI_RANGE_DIRECT)
    run_extra+=(--log-level info --log-file "$tmp/multi-range-engine.log")
fi
if [[ ${PODISH_VK_LIMITS_PROBE:-0} == 1 ]]; then extra+=(-DPODISH_VK_LIMITS_PROBE); fi
if [[ ${PODISH_VK_IMAGE_LIMITS_PROBE:-0} == 1 ]]; then extra+=(-DPODISH_VK_IMAGE_LIMITS_PROBE); fi
if [[ ${PODISH_VK_INFLIGHT_CLOSE:-0} == 1 ]]; then
    extra+=(-DPODISH_VK_INFLIGHT_CLOSE)
    if [[ ${PODISH_VK_CARDINALITY_CLOSE:-0} == 1 ]]; then extra+=(-DPODISH_VK_CARDINALITY_CLOSE); fi
    run_extra+=(--log-level info --log-file "$tmp/engine.log")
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
if [[ -n "${PODISH_VK_READY_GRAPHICS_LOG:-}" ]]; then
    run_extra+=(--log-level info --log-file "$PODISH_VK_READY_GRAPHICS_LOG")
fi
if [[ ${PODISH_VK_MULTI_RANGE_DIRECT:-0} == 1 ]]; then
    PODISH_KOSMICKRISP_LIBRARY="$driver" "${DOTNET:-dotnet}" "$cli" run --rm --network private \
        "${run_extra[@]}" --rootfs "$root" -- /probe | tee "$tmp/multi-range-output.log"
    if grep -q '^PASS: direct multi-range ' "$tmp/multi-range-output.log"; then
        grep -E 'Vulkan shared host imports 4, direct guest mappings 4([^0-9]|$)' "$tmp/multi-range-engine.log"
    elif tr -d '\r' < "$tmp/multi-range-output.log" | grep -qx 'SKIP: no compatible coherent host-import memory type'; then
        exit 77 # Explicitly not a passing direct-import gate.
    else
        echo 'Missing direct-import result' >&2
        exit 1
    fi
else
    PODISH_KOSMICKRISP_LIBRARY="$driver" "${DOTNET:-dotnet}" "$cli" run --rm --network private \
        "${run_extra[@]}" --rootfs "$root" -- /probe
fi

if [[ ${PODISH_VK_INFLIGHT_CLOSE:-0} == 1 ]]; then
    # Require host evidence from an actual VK_NOT_READY observation under
    # the owner close gate and matching native device destruction.
    grep 'Direct Vulkan owner closed with native fence NOT_READY' "$tmp/engine.log"
    grep 'Direct Vulkan deferred native device retired and destroyed' "$tmp/engine.log"
    # Match every observed in-flight close to retirement of the same
    # opaque device token; do not infer success from an unrelated close.
    sed -n 's/.*owner closed with native fence NOT_READY.*(device \([0-9]*\)).*/\1/p' "$tmp/engine.log" | sort > "$tmp/closed"
    charged_objects=3
    if [[ ${PODISH_VK_CARDINALITY_CLOSE:-0} == 1 ]]; then charged_objects=256; fi
    sed -n "s/.*owner closed with native fence NOT_READY.*(device \([0-9]*\)); native memory objects=$charged_objects bytes=[1-9][0-9]*.*/\1/p" "$tmp/engine.log" | sort > "$tmp/charged"
    diff -u "$tmp/closed" "$tmp/charged"
    sed -n 's/.*deferred native device retired and destroyed (device \([0-9]*\)); native memory objects=0 bytes=0.*/\1/p' "$tmp/engine.log" | sort > "$tmp/retired"
    diff -u "$tmp/closed" "$tmp/retired"
fi


if [[ -n "${PODISH_VK_READY_GRAPHICS_LOG:-}" ]]; then
    # Native observation and retirement must refer to the same actual queue.
    sed -n 's/.*ready graphics native fence NOT_READY.*(queue \([0-9]*\)) domain=\([0-9]*\).*/\1 \2/p' "$PODISH_VK_READY_GRAPHICS_LOG" | sort > "$tmp/graphics-running"
    sed -n 's/.*ready graphics retired by actual native fence (queue \([0-9]*\)) domain=\([0-9]*\).*/\1 \2/p' "$PODISH_VK_READY_GRAPHICS_LOG" | sort > "$tmp/graphics-retired"
    test -s "$tmp/graphics-running"
    diff -u "$tmp/graphics-running" "$tmp/graphics-retired"
    grep 'Direct Vulkan ready graphics native fence NOT_READY' "$PODISH_VK_READY_GRAPHICS_LOG"
    grep 'Direct Vulkan ready graphics retired by actual native fence' "$PODISH_VK_READY_GRAPHICS_LOG"
fi

# Optional acceptance requires two genuinely submitted native fences in
# flight at the same time, and a distinct successful retirement for each.
if [[ "${PODISH_VK_REQUIRE_TWO_INFLIGHT:-0}" == 1 ]]; then
    test -n "${PODISH_VK_READY_GRAPHICS_LOG:-}"
    sed -n 's/.*ready graphics two native fences NOT_READY (queue \([0-9]*\)) submissions=\([0-9]*\),\([0-9]*\).*/\1 \2 \3/p' "$PODISH_VK_READY_GRAPHICS_LOG" |
        awk '{print $1, $2; print $1, $3}' | sort > "$tmp/graphics-pairs"
    sed -n 's/.*ready graphics concurrent item retired (queue \([0-9]*\)) submission=\([0-9]*\).*/\1 \2/p' "$PODISH_VK_READY_GRAPHICS_LOG" | sort > "$tmp/graphics-pair-retired"
    test -s "$tmp/graphics-pairs"
    diff -u "$tmp/graphics-pairs" "$tmp/graphics-pair-retired"
    grep 'Direct Vulkan ready graphics two native fences NOT_READY' "$PODISH_VK_READY_GRAPHICS_LOG"
    grep 'Direct Vulkan ready graphics concurrent item retired' "$PODISH_VK_READY_GRAPHICS_LOG"
fi
