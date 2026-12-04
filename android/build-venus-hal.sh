#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 3 ]]; then
    echo "Usage: $0 ANDROID_NDK MESA_26.2.7_ARCHIVE BUILD_ROOT" >&2
    exit 2
fi

android_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
ndk_dir="$(cd -- "$1" && pwd -P)"
mesa_archive="$(cd -- "$(dirname -- "$2")" && pwd -P)/$(basename -- "$2")"
case "$(uname -s)" in
    Darwin) ndk_host=darwin-x86_64 ;;
    Linux) ndk_host=linux-x86_64 ;;
    *) echo 'The Android NDK build requires a macOS or Linux host.' >&2; exit 2 ;;
esac
tools_dir="$ndk_dir/toolchains/llvm/prebuilt/$ndk_host/bin"
if [[ ! -x "$tools_dir/aarch64-linux-android33-clang" ]]; then
    echo "Android API 33 Clang was not found under $tools_dir." >&2
    exit 2
fi
mesa_sha256=04294f75d22e9f61cd1e050206bc48b3d39366e788f1803a3368e3d5a872ce18
if [[ "$(shasum -a 256 "$mesa_archive" | cut -d ' ' -f 1)" != "$mesa_sha256" ]]; then
    echo 'The input must be the pinned Mesa 26.2.7 release archive.' >&2
    exit 2
fi

mkdir -p -- "$3"
build_root="$(cd -- "$3" && pwd -P)"
work_dir="$(mktemp -d "$build_root/mesa-android.XXXXXX")"
tar -xf "$mesa_archive" -C "$work_dir"
source_dir="$work_dir/mesa-26.2.7"
git -C "$source_dir" apply \
    "$android_dir/mesa/0001-add-podish-vulkan-transport.patch" \
    "$android_dir/mesa/0002-podish-gralloc-layout.patch"

python3 - "$tools_dir" "$work_dir/android-aarch64.ini" <<'PY'
from pathlib import Path
import sys

tools = Path(sys.argv[1])
cross = Path(sys.argv[2])


def meson_string(path: Path) -> str:
    escaped = str(path).replace("\\", "\\\\").replace("'", "\\'")
    return f"'{escaped}'"


binaries = {
    "c": "aarch64-linux-android33-clang",
    "cpp": "aarch64-linux-android33-clang++",
    "ar": "llvm-ar",
    "strip": "llvm-strip",
}
entries = "\n".join(f"{key} = {meson_string(tools / value)}" for key, value in binaries.items())
cross.write_text(f"""[binaries]
{entries}

[host_machine]
system = 'android'
cpu_family = 'aarch64'
cpu = 'armv8'
endian = 'little'

[built-in options]
cpp_link_args = ['-static-libstdc++']
""")
PY

build_dir="$work_dir/build"
meson setup "$build_dir" "$source_dir" \
    --cross-file "$work_dir/android-aarch64.ini" --buildtype release \
    --force-fallback-for=libdrm,expat,zlib -Dallow-fallback-for=libdrm \
    -Dplatforms=android -Dplatform-sdk-version=33 -Dandroid-stub=true \
    -Dandroid-libbacktrace=disabled -Dandroid-libperfetto=disabled \
    -Dvulkan-drivers=virtio -Dgallium-drivers= -Degl=disabled -Dopengl=false \
    -Dllvm=disabled -Dshader-cache=disabled -Ddefault_library=static
meson compile -C "$build_dir" vulkan_virtio
cp "$build_dir/src/virtio/vulkan/libvulkan_virtio.so" "$work_dir/vulkan.virtio.so"
printf 'Android Vulkan HAL: %s\n' "$work_dir/vulkan.virtio.so"
