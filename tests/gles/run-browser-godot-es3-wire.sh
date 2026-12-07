#!/usr/bin/env bash
# Build and run a standalone AArch64 guest through the published Browser
# GLES transport. This fixture needs no Android SDK or full Android image.
# All generated files are confined to a fresh caller-supplied scratch dir.
set -euo pipefail
if [[ $# != 4 ]]; then
    echo "Usage: $0 CLI_DLL PUBLISHED_WWWROOT ANGLE_MODULE NEW_SCRATCH" >&2
    exit 2
fi
cli="$(cd "$(dirname "$1")" && pwd -P)/$(basename "$1")"
wwwroot="$(cd "$2" && pwd -P)"
module="$(cd "$3" && pwd -P)"
mkdir "$4"
scratch="$(cd "$4" && pwd -P)"
repo="$(cd "$(dirname "$0")/../.." && pwd -P)"
mkdir "$scratch/root" "$scratch/tmp" "$scratch/zig-global-cache" "$scratch/zig-local-cache"
# .NET on macOS requires a TMPDIR without a trailing slash.
export TMPDIR="$scratch/tmp" ZIG_GLOBAL_CACHE_DIR="$scratch/zig-global-cache"
export ZIG_LOCAL_CACHE_DIR="$scratch/zig-local-cache"
"${ZIG:-zig}" cc -target aarch64-linux-musl -static -O2 -Wall -Wextra -Werror \
    -I"$repo/tests/android" -I"$repo/graphics/guest/include" \
    "$repo/tests/gles/browser-godot-es3-wire.c" -o "$scratch/root/init"
tar -C "$scratch/root" --format ustar -cf "$scratch/root.tar" init
(cd "$scratch"; "${DOTNET:-dotnet}" "$cli" import "$scratch/root.tar" localhost/browser-godot-es3-wire:probe)
# Preserve the source site and module. Use APFS clones where available.
if [[ "$(uname -s)" = Darwin ]]; then
    cp -cR "$wwwroot" "$scratch/wwwroot"
else
    cp -R "$wwwroot" "$scratch/wwwroot"
fi
mkdir -p "$scratch/wwwroot/angle-webgpu"
for file in angle-webgpu.mjs angle-webgpu.wasm gles-commands.mjs; do
    cp "$module/$file" "$scratch/wwwroot/angle-webgpu/$file"
done
image_dir="$scratch/.fiberpod/oci/images/localhost_browser-godot-es3-wire_probe"
if [[ ! -f "$image_dir/image.json" ]]; then
    image_dir="$scratch/.fiberpod/oci/images/arm64@localhost_browser-godot-es3-wire_probe"
fi
if [[ ! -f "$image_dir/image.json" ]]; then
    echo "FAIL: imported guest OCI image not found" >&2
    exit 1
fi
cp -R "$image_dir" "$scratch/wwwroot/browser-godot-es3-wire"
GLES_PROBE_IMAGE=/browser-godot-es3-wire/image.json \
GLES_PROBE_EXPECTED='PASS: actual Browser GLES3 wire UBO/sync/high pointers' \
    node "$repo/tests/android/run-generated-gles-browser.mjs" "$scratch/wwwroot" "$scratch/canvas.png" \
    2>&1 | tee "$scratch/console.log"
if grep -E 'Browser ANGLE GLES opcode [0-9]+ is unavailable|Error while parsing WGSL|\[Invalid (ShaderModule|RenderPipeline|CommandBuffer)\]|Error: 2 - message:|WEBGPU ERROR' "$scratch/console.log"; then
    echo "FAIL: ANGLE/WebGPU validation diagnostics in the wire probe" >&2
    exit 1
fi
