#!/usr/bin/env bash
# Build only the dex-containing services module from the pinned, patched Android tree.
set -eo pipefail

if [[ $# != 3 ]]; then
    echo "Usage: $0 <patched-android-source> <pinned-redroid-patches> <new-output-directory>" >&2
    exit 2
fi
if [[ "$(uname -s):$(uname -m)" != Linux:x86_64 ]]; then
    echo "Requires an x86_64 Linux Android build host (see android/README.md)." >&2
    exit 1
fi
script_dir="$(cd "$(dirname "$0")" && pwd)"
source_dir="$(cd "$1" && pwd)"
redroid="$(cd "$2" && pwd)"
out_dir="$(python3 -c 'import pathlib,sys; print(pathlib.Path(sys.argv[1]).resolve())' "$3")"
[[ ! -e "$out_dir" ]] || { echo "Output directory must not exist" >&2; exit 1; }
[[ -f "$source_dir/build/envsetup.sh" ]] || { echo "Missing synced AOSP build tree" >&2; exit 1; }
[[ "$(git -C "$source_dir/.repo/manifests" rev-parse HEAD)" == f5d5c1675fabbca4cebc0d1b618ff6f7b6f14025 ]] || { echo "Wrong AOSP manifest revision" >&2; exit 1; }
[[ "$(git -C "$redroid" rev-parse HEAD)" == a5c70c0dd89c12b5027c902ab4182f31d38f3bb7 ]] || { echo "Wrong ReDroid patch revision" >&2; exit 1; }
git -C "$source_dir/frameworks/base" apply --reverse --check \
    "$script_dir/patches/frameworks/base/0003-skip-unavailable-lmkd-on-podish.patch"
git -C "$source_dir/system/core" apply --reverse --check \
    "$script_dir/patches/system/core/0006-skip-lmkd-on-podish.patch"
mkdir -p "$out_dir"
{
    printf 'aosp_manifest=%s\n' "$(git -C "$source_dir/.repo/manifests" rev-parse HEAD)"
    printf 'redroid_patches=%s\n' "$(git -C "$redroid" rev-parse HEAD)"
    printf 'frameworks_base=%s\n' "$(git -C "$source_dir/frameworks/base" rev-parse HEAD)"
    printf 'system_core=%s\n' "$(git -C "$source_dir/system/core" rev-parse HEAD)"
    printf 'product=redroid_arm64_only-userdebug\nmodule=services\nWITH_DEXPREOPT=false\n'
    cd "$script_dir"
    sha256sum patches/frameworks/base/0003-skip-unavailable-lmkd-on-podish.patch \
        patches/system/core/0006-skip-lmkd-on-podish.patch
} > "$out_dir/source-provenance.txt"
(
    cd "$source_dir"
    # Use a separate Soong output so a prior dexpreopt build is not reused.
    export OUT_DIR="$out_dir/soong"
    source build/envsetup.sh
    lunch redroid_arm64_only-userdebug
    m WITH_DEXPREOPT=false services
) 2>&1 | tee "$out_dir/build.log"

jar="$out_dir/soong/target/product/redroid_arm64_only/system/framework/services.jar"
# A dex-stripped jar cannot be used with the stock preoptimized artifacts.
python3 - "$jar" "$out_dir/framework-overlay.tar" <<'PY'
import pathlib
import sys
import tarfile
import zipfile

jar, output = map(pathlib.Path, sys.argv[1:])
with zipfile.ZipFile(jar) as z:
    if "classes.dex" not in z.namelist() or not z.read("classes.dex").startswith(b"dex\n"):
        raise SystemExit("Built services.jar has no executable classes.dex; do not overlay it")
    if z.testzip() is not None:
        raise SystemExit("Invalid services.jar")
with tarfile.open(output, "w") as tar:
    stat = jar.stat()
    info = tarfile.TarInfo("system/framework/services.jar")
    info.size = stat.st_size
    info.mode = 0o644
    with jar.open("rb") as data:
        tar.addfile(info, data)
    # All three are present in the stock lean image and belong to the OLD jar.
    for path in [*(f"system/framework/oat/arm64/.wh.services.{suffix}"
                   for suffix in ("art", "odex", "vdex")),
                 "system/framework/.wh.services.jar.prof",
                 "system/framework/.wh.services.jar.bprof"]:
        whiteout = tarfile.TarInfo(path)
        whiteout.mode = 0o644
        tar.addfile(whiteout)
print(f"Created {output}; run with fresh guest data, not old ART caches")
PY
sha256sum "$jar" "$out_dir/framework-overlay.tar" | tee "$out_dir/sha256.txt"
