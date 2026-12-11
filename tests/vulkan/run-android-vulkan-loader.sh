#!/usr/bin/env bash
# Isolated stock Android 13 libvulkan.so fixture using the generated HAL.
# The user's rootfs is read-only input; copy actual dependency closure only.
set -euo pipefail
if [[ $# != 4 ]]; then
    echo "Usage: $0 PODISH_CLI_DLL ANDROID13_ROOTFS KOSMICKRISP_LIBRARY VULKAN_HEADERS_INCLUDE_DIR" >&2
    exit 2
fi
cli=$1 android=$2 driver=$3 headers=$4
if [[ ${PODISH_VK_STOCK_SYNC2_PRESENT:-0} == 1 && ${PODISH_VK_STOCK_NATIVE_BUFFER:-0} != 1 ]]; then
    echo 'Sync2 presentation needs the actual native buffer profile.' >&2
    exit 2
fi
if [[ ${PODISH_VK_STOCK_PROMOTED:-0} == 1 && ${PODISH_VK_STOCK_NATIVE_BUFFER:-0} == 1 ]]; then
    echo 'Run the promoted and native-buffer probes separately.' >&2
    exit 2
fi
if [[ ${PODISH_VK_STOCK_NATIVE_BUFFER:-0} != 1 &&
      ( ${PODISH_VK_STOCK_COLOR_BUFFER:-0} == 1 || ${PODISH_VK_STOCK_WINDOW:-0} == 1 ||
        ${PODISH_VK_STOCK_PRESENT:-0} == 1 ) ]]; then
    echo 'Color/presentation/window probes require PODISH_VK_STOCK_NATIVE_BUFFER=1.' >&2
    exit 2
fi
if [[ ${PODISH_VK_STOCK_PRESENT:-0} == 1 && ${PODISH_VK_STOCK_COLOR_BUFFER:-0} != 1 ]]; then
    echo 'Stock presentation requires PODISH_VK_STOCK_COLOR_BUFFER=1.' >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
tmp=$(mktemp -d "${TMPDIR:-/tmp}/podish-vulkan.XXXXXX")
trap 'rm -rf "$tmp"' EXIT
root="$tmp/root"
runtime=apex/com.android.runtime
mkdir -p "$root/$runtime/bin" "$root/$runtime/lib64/bionic" "$root/system/bin" "$root/system/lib64" "$root/vendor/lib64/hw"
cp "$android/$runtime/bin/linker64" "$root/$runtime/bin/"
cp "$android/$runtime/lib64/bionic/"*.so "$root/$runtime/lib64/bionic/"
ln -s "/$runtime/bin/linker64" "$root/system/bin/linker64"
for lib in libc libdl libm libdl_android; do ln -s "/$runtime/lib64/bionic/$lib.so" "$root/system/lib64/$lib.so"; done
# No replacements for the Android loader or its Android dependencies.
# Some APEX dependencies have absolute guest symlinks; resolve inside source root.
"${PYTHON:-python3}" - "$android" "$root" "${READELF:-llvm-readelf}" <<'PY'
from pathlib import Path
import os, re, shutil, subprocess, sys
src, dst, readelf = Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3]
dirs = [src/'system/lib64', src/'system_ext/lib64', src/'product/lib64', src/'vendor/lib64', src/'odm/lib64']
dirs += [p/'lib64' for p in (src/'apex').iterdir() if p.is_dir()]
dirs += [src/'apex/com.android.runtime/lib64/bionic']
def source(name):
    for d in dirs:
        p = d/name
        for _ in range(16):
            if not p.is_symlink(): break
            t = os.readlink(p); p = src/t.lstrip('/') if t.startswith('/') else p.parent/t
        if p.is_file(): return p
    raise FileNotFoundError(name)
q=['libvulkan.so','liblog.so']; seen=set()
if os.environ.get('PODISH_VK_STOCK_WINDOW') == '1': q += ['libmediandk.so']
while q:
    name=q.pop()
    if name in seen: continue
    seen.add(name)
    p=source(name)
    target=dst/'system/lib64'/name
    if not target.is_symlink(): shutil.copyfile(p,target)
    dynamic=subprocess.check_output([readelf,'-d',str(p)],text=True)
    q+=re.findall(r'Shared library: \[([^]]+)\]',dynamic)
print(f'Copied stock loader dependency closure: {len(seen)} libraries')
PY
# Fixture-only HAL file; the probe initializes an isolated Bionic property area.
"${PYTHON:-python3}" "$repo/graphics/bridge/generate.py" "$root/vendor/lib64/hw/vulkan.podish-direct.so" --hal
cat > "$tmp/start.S" <<'ASM'
.text
.globl _start
.type _start,%function
_start:
    bl main
    mov x8,#93
    svc #0
ASM
extra=()
probe="$here/android-vulkan-loader-probe.c"
if [[ ${PODISH_VK_PASSTHROUGH_WORKLOAD:-0} == 1 ]]; then
    probe="$here/passthrough-workload-probe.c"
    extra+=("-DPODISH_EXPECT_API_MINOR=${PODISH_VK_EXPECT_API_MINOR:-4}" -mno-outline-atomics)
    if [[ ${PODISH_VK_ABNORMAL_EXIT:-0} == 1 ]]; then extra+=(-DPODISH_ABNORMAL_EXIT); fi
    if [[ ${PODISH_VK_ABNORMAL_BLOCKED:-0} == 1 ]]; then extra+=(-DPODISH_ABNORMAL_EXIT -DPODISH_ABNORMAL_BLOCKED); fi
    if [[ ${PODISH_VK_ARENA_STRESS:-0} == 1 ]]; then extra+=(-DPODISH_ARENA_STRESS); fi
fi
if [[ ${PODISH_VK_STOCK_SYNC2_PRESENT:-0} == 1 ]]; then extra+=(-DPODISH_VK_STOCK_SYNC2_PRESENT); fi
if [[ ${PODISH_VK_STOCK_PROMOTED:-0} == 1 ]]; then extra+=(-DPODISH_VK_STOCK_PROMOTED); fi
if [[ ${PODISH_VK_LIMITS_PROBE:-0} == 1 ]]; then extra+=(-DPODISH_VK_LIMITS_PROBE); fi
if [[ ${PODISH_VK_IMAGE_LIMITS_PROBE:-0} == 1 ]]; then extra+=(-DPODISH_VK_IMAGE_LIMITS_PROBE); fi
extra_sources=()
extra_libs=()
if [[ ${PODISH_VK_STOCK_WINDOW:-0} == 1 ]]; then extra+=(-DPODISH_VK_STOCK_WINDOW); fi
if [[ ${PODISH_VK_STOCK_NATIVE_BUFFER:-0} == 1 ]]; then
    extra+=(-DPODISH_VK_STOCK_NATIVE_BUFFER -isystem "${PODISH_VK_ANDROID_STUB_HEADERS:?required Android HAL headers}")
    cp "${PODISH_VK_GRALLOC_LIBRARY:?required built gralloc module}" "$root/vendor/lib64/hw/gralloc.podish.so"
    export PODISH_DIRECT_VULKAN_NATIVE_BUFFER=1
fi
if [[ ${PODISH_VK_STOCK_COLOR_BUFFER:-0} == 1 ]]; then
    extra+=(-DPODISH_VK_STOCK_COLOR_BUFFER)
    export PODISH_VK_STOCK_DRAW=1
fi
if [[ ${PODISH_VK_STOCK_PRESENT:-0} == 1 ]]; then
    extra+=(-DPODISH_VK_STOCK_PRESENT -I"$repo/android/hwc")
    if [[ ${PODISH_VK_STOCK_ORIENTATION_CAPTURE:-0} == 1 ]]; then
        extra+=(-DPODISH_VK_STOCK_ORIENTATION_CAPTURE)
    fi
    if [[ ${PODISH_VK_STOCK_ACQUIRE_TIMEOUT:-0} == 1 ]]; then
        extra+=(-DPODISH_VK_STOCK_ACQUIRE_TIMEOUT)
    fi
    extra_sources+=("$repo/android/hwc/wayland.c")
    extra_libs+=("$root/system/lib64/liblog.so")
fi
if [[ ${PODISH_VK_STOCK_DRAW:-0} == 1 ]]; then
    extra+=(-DPODISH_VK_STOCK_DRAW)
fi
"${CLANG:-clang}" "${extra[@]}" --target=aarch64-linux-android33 -ffreestanding -fPIE -O2 -Wall -Wextra -Werror -nostdlib -fuse-ld=lld \
    -I"$headers" -Wl,--dynamic-linker=/system/bin/linker64 -Wl,-e,_start -pie "$tmp/start.S" "$probe" "${extra_sources[@]}" \
    "$root/$runtime/lib64/bionic/libdl.so" "$root/$runtime/lib64/bionic/libc.so" "${extra_libs[@]}" -o "$root/probe"
run_extra=()
if [[ ${PODISH_VK_STOCK_WINDOW:-0} == 1 && ${PODISH_VK_STOCK_WINDOW_BINDER:-1} == 1 ]]; then
    run_extra+=(--android-binder)
fi
if [[ ${PODISH_VK_SMP:-0} == 1 ]]; then
    run_extra+=(--vcpus 4)
fi
if [[ ${PODISH_VK_STOCK_PRESENT:-0} == 1 ]]; then
    run_extra+=(--wayland-server --wayland-desktop-size 160x160 --compositor "${PODISH_VK_COMPOSITOR:?compositor framework}")
    if [[ -n "${PODISH_VK_PRESENT_LOG:-}" ]]; then
        run_extra+=(--log-level debug --log-file "$PODISH_VK_PRESENT_LOG")
    fi
fi
if [[ -n "${PODISH_VK_PASSTHROUGH_LOG:-}" ]]; then
    run_extra+=(--log-level info --log-file "$PODISH_VK_PASSTHROUGH_LOG")
fi
if [[ -n "${PODISH_VK_READY_GRAPHICS_LOG:-}" ]]; then
    run_extra+=(--log-level info --log-file "$PODISH_VK_READY_GRAPHICS_LOG")
fi
PODISH_DIRECT_VULKAN_HAL=1 PODISH_KOSMICKRISP_LIBRARY="$driver" "${DOTNET:-dotnet}" "$cli" run --rm --network private "${run_extra[@]}" --env LD_LIBRARY_PATH=/vendor/lib64/hw --rootfs "$root" -- /probe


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
