#!/usr/bin/env bash
# Build the macOS direct shared-backing native ANGLE variant in a dedicated,
# dependency-synced checkout. The stock XCFramework builder is unchanged.
set -euo pipefail
if [[ $# != 1 ]]; then
    echo "Usage: $0 DEDICATED_ANGLE_CHECKOUT" >&2
    exit 2
fi
here=$(cd "$(dirname "$0")" && pwd)
src=$(cd "$1" && pwd)
revision=3a08fe158c95b95504fc913b3f499951adf1f92a
if [[ $(git -C "$src" rev-parse HEAD) != "$revision" ]]; then
    echo "Expected ANGLE revision $revision" >&2
    exit 1
fi
changes=$(git -C "$src" diff --name-only HEAD | grep -v -E '^(BUILD.gn|src/libANGLE/renderer/metal/metal_backend.gni)$' || true)
if [[ -n "$changes" ]]; then
    echo "Use a dedicated checkout without unrelated ANGLE source modifications:" >&2
    echo "$changes" >&2
    exit 1
fi
patch="$here/host-angle/angle-build.patch"
if git -C "$src" apply --check "$patch"; then
    git -C "$src" apply "$patch"
elif ! git -C "$src" apply --reverse --check "$patch"; then
    echo "ANGLE checkout has incompatible source changes" >&2
    exit 1
fi
cp "$here/host-angle/linear-copy.mm" "$src/src/libGLESv2/podish_linear_copy.mm"
cd "$src"
out=out/podish-metal
buildtools/mac/gn gen "$out" --args='is_debug=false symbol_level=0 target_cpu="arm64" angle_enable_metal=true angle_enable_wgpu=false angle_enable_gl=false angle_enable_vulkan=false angle_enable_null=false angle_build_all=false treat_warnings_as_errors=false podish_angle_metal_runtime_shaders=true'
ninja -C "$out" -j "${PODISH_ANGLE_JOBS:-12}" libEGL libGLESv2
echo "PODISH_ANGLE_DIR=$src/$out"
