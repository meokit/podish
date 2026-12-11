#!/usr/bin/env bash
# Run a normal synthetic guest capacity probe on the published Android Browser
# runtime's actual default temporary overlay. Does not boot full Android.
set -euo pipefail
repo="$(cd "$(dirname "$0")/../.." && pwd)"
cli="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"
wwwroot="$(cd "$2" && pwd)"
mkdir "$3"
out="$(cd "$3" && pwd)"
export DOTNET="${DOTNET:-dotnet}"
mkdir "$out/root"
zig cc -target aarch64-linux-musl -static -O2 -Wall -Wextra -Werror \
    "$repo/tests/android/statfs-capacity-probe.c" -o "$out/root/init"
python3 - "$out" <<'PY'
import sys, pathlib, tarfile
out = pathlib.Path(sys.argv[1])
with tarfile.open(out / "rootfs.tar", "w", format=tarfile.USTAR_FORMAT) as tar:
    info = tar.gettarinfo(str(out / "root/init"), arcname="init")
    info.uid = info.gid = info.mtime = 0
    info.uname = info.gname = ""
    with (out / "root/init").open("rb") as source:
        tar.addfile(info, source)
PY
(cd "$out"; "$DOTNET" "$cli" --root "$out/.fiberpod" import "$out/rootfs.tar" localhost/statfs-capacity:probe)
# Private copied publish and image, never modify caller's assets.
cp -R "$wwwroot" "$out/wwwroot"
image="$out/.fiberpod/oci/images/arm64@localhost_statfs-capacity_probe"
test -f "$image/image.json"
cp -R "$image" "$out/wwwroot/statfs-capacity"
GLES_PROBE_IMAGE=/statfs-capacity/image.json \
GLES_PROBE_EXPECTED='PASS: actual guest root statfs and fstatfs' \
    node "$repo/tests/android/run-generated-gles-browser.mjs" "$out/wwwroot" "$out/probe.png" \
    2>&1 | tee "$out/probe.log"
python3 - "$repo/spec/android/device-v1.json" "$out/probe.log" <<'PY'
import json, pathlib, re, sys
quota = json.loads(pathlib.Path(sys.argv[1]).read_text())["defaults"]["memoryMiB"]
expected = quota * 1024 * 1024 // 4096
log = pathlib.Path(sys.argv[2]).read_text()
for label in ("statfs", "fstatfs", "after write"):
    if not re.search(r"\b" + label + rf" blocks={expected} free=\d+ available=[1-9]\d* block_size=4096", log):
        sys.exit(f"Missing expected {label} real guest capacity for {quota} MiB profile")
print(f"PASS: actual Browser guest reports default {quota} MiB quota")
PY
