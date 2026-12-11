#!/usr/bin/env bash
# Build and run a standalone AArch64 guest through the published Browser
# GLES transport. This fixture needs no Android SDK or full Android image.
# All generated files are confined to a fresh caller-supplied scratch dir.
set -euo pipefail
if [[ $# != 4 && $# != 5 ]]; then
    echo "Usage: $0 CLI_DLL PUBLISHED_WWWROOT ANGLE_MODULE NEW_SCRATCH [transfer-bench|readback|readback-concurrent|readback-output-validation|readback-stop|godot-es3|large-texture|large-texture-4k|large-texture-4k-bound|large-texture-concurrent|upload-bench-64|upload-bench-256|upload-bench-1024|external-upload-validation|resident-buffer|resident-buffer-large-map|resident-buffer-validation|resident-buffer-stop|pbo-image|pbo-image-direct|gles-lifecycle]" >&2
    exit 2
fi
defines=()
case "${5:-godot-es3}" in
    gles-lifecycle) fixture=browser-static-lifecycle-wire; expected='PASS: actual Browser GLES independent sessions map/fence/close' ;;
    transfer-bench) fixture=browser-transfer-benchmark-wire; expected='PASS: actual Browser transfer benchmark wire'; defines=(-pthread) ;;
    readback) fixture=browser-readback-wire; expected='PASS: actual Browser strict readback wire' ;;
    readback-concurrent) fixture=browser-readback-wire; expected='PASS: actual Browser strict readback wire'; defines=(-DPODISH_READBACK_CONCURRENT -pthread) ;;
    readback-output-validation) fixture=browser-readback-wire; expected='PASS: actual Browser strict readback wire'; defines=(-DPODISH_READBACK_OUTPUT_VALIDATION) ;;
    readback-stop) fixture=browser-readback-wire; expected='PASS: actual Browser strict readback wire'; export GLES_SHARED_LIFECYCLE_TEST=readback-stop ;;
    godot-es3) fixture=browser-godot-es3-wire; expected='PASS: actual Browser GLES3 wire UBO/sync/high pointers' ;;
    large-texture) fixture=browser-large-texture-wire; expected='PASS: actual Browser large RGBA8 texture wire' ;;
    resident-buffer|resident-buffer-large-map) fixture=browser-resident-buffer-wire; expected='PASS: actual Browser resident buffer wire'
        if [[ "${5:-}" == resident-buffer-large-map ]]; then defines=(-DPODISH_BUFFER_LARGE_MAP); fi ;;
    resident-buffer-validation) fixture=browser-resident-buffer-wire; expected='PASS: actual Browser resident buffer wire'; defines=(-DPODISH_BUFFER_LARGE_MAP -DPODISH_BUFFER_DIRECT_VALIDATION) ;;
    resident-buffer-stop) fixture=browser-resident-buffer-wire; expected='PASS: actual Browser resident buffer wire'; export GLES_SHARED_LIFECYCLE_TEST=stop; export GLES_UPLOAD_WAIT_US=0 ;;
    pbo-image) fixture=browser-pbo-image-wire; expected='PASS: actual Browser PBO image snapshot and padded wire' ;;
    pbo-image-direct) fixture=browser-pbo-image-wire; expected='PASS: actual Browser PBO image snapshot and padded wire'; defines=(-DPODISH_PBO_DIRECT_TEST) ;;
    shared-upload-stop) fixture=browser-large-texture-wire; expected='PASS: actual Browser large RGBA8 texture wire'; export GLES_SHARED_LIFECYCLE_TEST=stop; export GLES_UPLOAD_WAIT_US=0 ;;
    external-upload-validation) fixture=browser-external-upload-validation-wire; expected='PASS: actual Browser external texture validation wire' ;;
    large-texture-4k) fixture=browser-large-texture-wire-4k; expected='PASS: actual Browser 4096x4096 RGBA8 texture wire and bounds'; defines=(-DPODISH_LARGE_TEXTURE_4K) ;;
    large-texture-concurrent) fixture=browser-large-texture-wire-4k; expected='PASS: actual Browser 4096x4096 RGBA8 texture wire and bounds'; defines=(-DPODISH_LARGE_TEXTURE_4K -DPODISH_UPLOAD_CONCURRENT -pthread) ;;
    upload-bench-64|upload-bench-256|upload-bench-1024) fixture=browser-large-texture-wire; expected='PASS: actual Browser large RGBA8 texture wire'; defines=(-DPODISH_UPLOAD_BENCH "-DPODISH_UPLOAD_SIZE=${5#upload-bench-}") ;;
    large-texture-4k-bound) fixture=browser-large-texture-wire-4k-bound; expected='PASS: actual Browser 4096x4096 tight RGBA8 texture wire and bounds'; defines=(-DPODISH_LARGE_TEXTURE_4K -DPODISH_LARGE_TEXTURE_BOUND_ONLY) ;;
    *) echo "Unknown GLES wire fixture" >&2; exit 2 ;;
esac
cli="$(cd "$(dirname "$1")" && pwd -P)/$(basename "$1")"
wwwroot="$(cd "$2" && pwd -P)"
module="$(cd "$3" && pwd -P)"
mkdir "$4"
scratch="$(cd "$4" && pwd -P)"
repo="$(cd "$(dirname "$0")/../.." && pwd -P)"
source="${fixture%-bound}"
source="${source%-4k}"
mkdir "$scratch/root" "$scratch/tmp" "$scratch/zig-global-cache" "$scratch/zig-local-cache"
# .NET on macOS requires a TMPDIR without a trailing slash.
export TMPDIR="$scratch/tmp" ZIG_GLOBAL_CACHE_DIR="$scratch/zig-global-cache"
export ZIG_LOCAL_CACHE_DIR="$scratch/zig-local-cache"
"${ZIG:-zig}" cc -target aarch64-linux-musl -static -O2 -Wall -Wextra -Werror \
    -I"$repo/tests/android" -I"$repo/graphics/guest/include" \
    ${defines[@]+"${defines[@]}"} "$repo/tests/gles/$source.c" -o "$scratch/root/init"
tar -C "$scratch/root" --format ustar -cf "$scratch/root.tar" init
(cd "$scratch"; "${DOTNET:-dotnet}" "$cli" --root "$scratch/.fiberpod" import "$scratch/root.tar" "localhost/$fixture:probe")
# Preserve the source site and module. Use APFS clones where available.
if [[ "$(uname -s)" = Darwin ]]; then
    cp -cR "$wwwroot" "$scratch/wwwroot"
else
    cp -R "$wwwroot" "$scratch/wwwroot"
fi
if [[ "${GLES_SHARED_LIFECYCLE_TEST:-}" = stop ]]; then
    python3 "$repo/tests/gles/instrument-shared-upload-stop.py" "$scratch/wwwroot"
elif [[ "${GLES_SHARED_LIFECYCLE_TEST:-}" = readback-stop ]]; then
    python3 "$repo/tests/gles/instrument-shared-readback-stop.py" "$scratch/wwwroot"
fi
if [[ "${5:-}" = transfer-bench ]]; then
    python3 "$repo/tests/gles/instrument-transfer-benchmark.py" "$scratch/wwwroot"
    export GLES_TRANSFER_CAPTURE=1
fi
mkdir -p "$scratch/wwwroot/angle-webgpu"
for file in angle-webgpu.mjs angle-webgpu.wasm gles-commands.mjs; do
    cp "$module/$file" "$scratch/wwwroot/angle-webgpu/$file"
done
image_dir="$scratch/.fiberpod/oci/images/localhost_${fixture}_probe"
if [[ ! -f "$image_dir/image.json" ]]; then
    image_dir="$scratch/.fiberpod/oci/images/arm64@localhost_${fixture}_probe"
fi
if [[ ! -f "$image_dir/image.json" ]]; then
    echo "FAIL: imported guest OCI image not found" >&2
    exit 1
fi
cp -R "$image_dir" "$scratch/wwwroot/$fixture"
GLES_PROBE_IMAGE="/$fixture/image.json" \
GLES_PROBE_EXPECTED="$expected" \
    node "$repo/tests/android/run-generated-gles-browser.mjs" "$scratch/wwwroot" "$scratch/canvas.png" \
    2>&1 | tee "$scratch/console.log"
if grep -E 'Browser ANGLE GLES opcode [0-9]+ is unavailable|Error while parsing WGSL|\[Invalid (ShaderModule|RenderPipeline|CommandBuffer)\]|Error: 2 - message:|WEBGPU ERROR' "$scratch/console.log"; then
    echo "FAIL: ANGLE/WebGPU validation diagnostics in the wire probe" >&2
    exit 1
fi
