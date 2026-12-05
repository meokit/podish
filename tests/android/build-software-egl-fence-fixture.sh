#!/usr/bin/env bash
# Creates a new diagnostic store. Never modifies the prepared base store.
set -euo pipefail
if [[ $# != 3 ]]; then
    echo "usage: $0 <NDK-aarch64-linux-android28-clang> <base-image.json> <new-output-dir>" >&2
    exit 2
fi
compiler="$1"
base="$2"
out="$3"
dir="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$dir/../.." && pwd)"
[[ ! -e "$out" ]] || { echo "Output directory already exists" >&2; exit 1; }
mkdir -p "$out/root/system/bin" "$out/root/vendor/etc/init"
"$compiler" -Wall -Wextra -Werror -O2 "$dir/software-egl-fence-probe.c" \
    -o "$out/root/system/bin/podish-egl-fence-probe" -lEGL -lGLESv2 -llog
cp "$dir/software-egl-fence-probe.rc" "$out/root/vendor/etc/init/podish-egl-fence-probe.rc"
# Only add two regular files, not replacement directory ownership/modes.
python3 - "$out" <<'PY'
from pathlib import Path
import sys
import tarfile
out = Path(sys.argv[1])
root = out / "root"
with tarfile.open(out / "probe.tar", "w") as archive:
    for rel, mode in (("system/bin/podish-egl-fence-probe", 0o755),
                      ("vendor/etc/init/podish-egl-fence-probe.rc", 0o644)):
        path = root / rel
        info = archive.gettarinfo(str(path), rel)
        info.uid = info.gid = 0
        info.uname = info.gname = ""
        info.mode = mode
        info.mtime = 0
        with path.open("rb") as data:
            archive.addfile(info, data)
PY
python3 "$repo/android/append-framework-overlay.py" "$base" "$out/probe.tar" "$out/image"
