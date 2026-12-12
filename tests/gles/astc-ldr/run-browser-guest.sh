#!/usr/bin/env bash
# AArch64 generated GLES thunks through the actual Browser worker and GPU.
set -euo pipefail
if [[ $# != 5 ]]; then
    echo "usage: $0 CLI_DLL WWWROOT ANGLE_MODULE REFERENCE_DIR NEW_SCRATCH" >&2
    exit 2
fi
cli="$(cd "$(dirname "$1")" && pwd -P)/$(basename "$1")"
wwwroot="$(cd "$2" && pwd -P)"
module="$(cd "$3" && pwd -P)"
reference="$(cd "$4" && pwd -P)"
mkdir "$5"
scratch="$(cd "$5" && pwd -P)"
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../../.." && pwd)"
mkdir "$scratch/root" "$scratch/tmp" "$scratch/zig-global-cache" "$scratch/zig-local-cache"
export TMPDIR="$scratch/tmp" ZIG_GLOBAL_CACHE_DIR="$scratch/zig-global-cache" ZIG_LOCAL_CACHE_DIR="$scratch/zig-local-cache"
"${ZIG:-zig}" cc -target aarch64-linux-musl -static -O2 -Wall -Wextra -Werror \
    -I"$repo/tests/android" -I"$repo/graphics/guest/include" -I"$reference" \
    -DASTC_BROWSER -DASTC_REFERENCE "$here/native-astc.c" -o "$scratch/root/init"
tar -C "$scratch/root" --format ustar -cf "$scratch/root.tar" init
(cd "$scratch"; "${DOTNET:-dotnet}" "$cli" --root "$scratch/.fiberpod" import "$scratch/root.tar" "localhost/astc-ldr:probe")
if [[ "$(uname -s)" = Darwin ]]; then cp -cR "$wwwroot" "$scratch/wwwroot"; else cp -R "$wwwroot" "$scratch/wwwroot"; fi
mkdir -p "$scratch/wwwroot/angle-webgpu"
for file in angle-webgpu.mjs angle-webgpu.wasm gles-commands.mjs; do
    cp "$module/$file" "$scratch/wwwroot/angle-webgpu/$file"
done
image_dir="$scratch/.fiberpod/oci/images/localhost_astc-ldr_probe"
if [[ ! -f "$image_dir/image.json" ]]; then image_dir="$scratch/.fiberpod/oci/images/arm64@localhost_astc-ldr_probe"; fi
[[ -f "$image_dir/image.json" ]]
cp -R "$image_dir" "$scratch/wwwroot/astc-ldr"
GLES_PROBE_IMAGE="/astc-ldr/image.json" GLES_PROBE_EXPECTED="PASS: actual Browser ASTC LDR wire" \
    node "$repo/tests/android/run-generated-gles-browser.mjs" "$scratch/wwwroot" "$scratch/canvas.png" \
    2>&1 | tee "$scratch/console.log"
if grep -E 'Browser ANGLE GLES opcode [0-9]+ is unavailable|Error while parsing WGSL|\[Invalid (ShaderModule|RenderPipeline|CommandBuffer)\]|Error: 2 - message:|WEBGPU ERROR' "$scratch/console.log"; then
    echo "FAIL: ANGLE/WebGPU validation diagnostics in the ASTC wire probe" >&2
    exit 1
fi
