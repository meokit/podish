#!/usr/bin/env bash
# Build and run a standalone AArch64 guest through the published Browser
# GLES transport. This fixture needs no Android SDK or full Android image.
# All generated files are confined to a fresh caller-supplied scratch dir.
set -euo pipefail
if [[ $# != 4 && $# != 5 ]]; then
    echo "Usage: $0 CLI_DLL PUBLISHED_WWWROOT ANGLE_MODULE NEW_SCRATCH [godot-es3|large-texture|large-texture-4k|large-texture-4k-bound|external-upload-validation|static-lifecycle|static-stop|static-error|static-pump-error]" >&2
    exit 2
fi
defines=()
case "${5:-godot-es3}" in
    static-lifecycle) fixture=browser-static-lifecycle-wire; expected='PASS: actual Browser GLES independent sessions map/fence/close' ;;
    static-error) fixture=browser-static-lifecycle-wire; expected='PASS: rejected static GLES result leaves guest output unchanged'; defines=(-DPODISH_STATIC_ERROR_TEST); export GLES_STATIC_LIFECYCLE_TEST=error ;;
    static-stop|static-pump-error) fixture=browser-static-lifecycle-wire; expected='LIFECYCLE host drained'; export GLES_STATIC_LIFECYCLE_TEST=${5#static-} ;;
    godot-es3) fixture=browser-godot-es3-wire; expected='PASS: actual Browser GLES3 wire UBO/sync/high pointers' ;;
    large-texture) fixture=browser-large-texture-wire; expected='PASS: actual Browser large RGBA8 texture wire' ;;
    external-upload-validation) fixture=browser-external-upload-validation-wire; expected='PASS: actual Browser external texture validation wire' ;;
    large-texture-4k) fixture=browser-large-texture-wire-4k; expected='PASS: actual Browser 4096x4096 RGBA8 texture wire and bounds'; defines=(-DPODISH_LARGE_TEXTURE_4K) ;;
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
(cd "$scratch"; "${DOTNET:-dotnet}" "$cli" import "$scratch/root.tar" "localhost/$fixture:probe")
# Preserve the source site and module. Use APFS clones where available.
if [[ "$(uname -s)" = Darwin ]]; then
    cp -cR "$wwwroot" "$scratch/wwwroot"
else
    cp -R "$wwwroot" "$scratch/wwwroot"
fi
if [[ -n "${GLES_STATIC_LIFECYCLE_TEST:-}" ]]; then
    [[ "${GLES_STATIC_ANGLE:-}" = 1 ]] || { echo "Static lifecycle test requires opt-in linked runtime"; exit 2; }
    python3 "$repo/tests/gles/static-angle-transport/instrument-guest-lifecycle.py" "$scratch/wwwroot" "$GLES_STATIC_LIFECYCLE_TEST"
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
