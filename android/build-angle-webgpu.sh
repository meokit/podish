#!/usr/bin/env bash
set -euo pipefail

prepare_only=false
if [[ ${1:-} == --prepare-only ]]; then
    prepare_only=true
    shift
fi
if [[ $# != 1 ]]; then
    echo "Usage: $0 [--prepare-only] BUILD_ROOT" >&2
    exit 2
fi

android_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
mkdir -p -- "$1"
build_root="$(cd -- "$1" && pwd -P)"
angle_url=https://chromium.googlesource.com/angle/angle.git
angle_revision=3a08fe158c95b95504fc913b3f499951adf1f92a
dawn_revision=0fcc604ef839dc3681bc7e6d49c97856b739d99b
depot_tools_url=https://chromium.googlesource.com/chromium/tools/depot_tools.git
depot_tools_revision=6b4124cfaa6b07ec7c2669ea7280ff554468aec8

checkout_revision() {
    local directory="$1" url="$2" revision="$3"
    if [[ ! -d "$directory" ]]; then
        git init --quiet "$directory"
        git -C "$directory" remote add origin "$url"
        git -C "$directory" fetch --depth=1 origin "$revision"
        git -C "$directory" checkout --detach FETCH_HEAD
    fi
    if [[ ! -d "$directory/.git" || "$(git -C "$directory" rev-parse HEAD)" != "$revision" ]]; then
        echo "Expected revision $revision in $directory" >&2
        exit 1
    fi
}

checkout_revision "$build_root/depot_tools" "$depot_tools_url" "$depot_tools_revision"
checkout_revision "$build_root/angle" "$angle_url" "$angle_revision"
export DEPOT_TOOLS_UPDATE=0
export PATH="$build_root/depot_tools:$PATH"

cd -- "$build_root/angle"
if [[ ! -f .gclient ]]; then
    cat > .gclient <<'EOF'
solutions = [{
  'name': '.',
  'url': 'https://chromium.googlesource.com/angle/angle.git',
  'deps_file': 'DEPS',
  'managed': False,
}]
EOF
fi
gclient sync --shallow --no-history
if [[ "$(git -C third_party/dawn rev-parse HEAD)" != "$dawn_revision" ]]; then
    echo "Expected ANGLE's Dawn revision $dawn_revision" >&2
    exit 1
fi

patch="$android_dir/angle-webgpu/0001-select-webgpu-in-webgpu-only-builds.patch"
if ! git apply --reverse --check "$patch" 2>/dev/null; then
    git apply "$patch"
fi

"$build_root/depot_tools/ensure_bootstrap"
out_dir=out/podish-webgpu
gn gen "$out_dir" --args='is_debug=false symbol_level=0 angle_enable_wgpu=true
angle_enable_gl=false angle_enable_metal=false angle_enable_null=false angle_enable_vulkan=false
dawn_maximal=false dawn_use_swiftshader=false dawn_enable_null=false'
if [[ "$prepare_only" == true ]]; then
    exit 0
fi
autoninja -C "$out_dir" libEGL libGLESv2

"${CC:-cc}" -std=c11 -O2 -Wall -Wextra -Werror -I include \
    "$android_dir/angle-webgpu/host-probe.c" -L "$out_dir" -lEGL -lGLESv2 \
    -Wl,-rpath,"$PWD/$out_dir" -o "$out_dir/podish-angle-webgpu-probe"
(cd -- "$out_dir" && ./podish-angle-webgpu-probe)
