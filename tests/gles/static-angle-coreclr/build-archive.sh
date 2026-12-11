#!/usr/bin/env bash
# Experimental archive only; never modifies the existing standalone build.
set -euo pipefail
if [[ $# != 5 ]]; then
    echo "Usage: $0 ANGLE_WASM_GRAPH ANGLE_INCLUDE_DIR EMDAWN_BUILD_DIR ZLIB_INCLUDE_DIR OUTPUT_DIR" >&2
    echo "Run with the Emscripten toolchain used by the pinned .NET SDK on PATH." >&2
    exit 2
fi
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../../.." && pwd -P)"
graph="$(cd -- "$1" && pwd -P)"
angle_include="$(cd -- "$2" && pwd -P)"
dawn="$(cd -- "$3" && pwd -P)"
zlib="$(cd -- "$4" && pwd -P)"
: "${EMDAWN_WEBGPU_SOURCE:?Set EMDAWN_WEBGPU_SOURCE to pinned webgpu.cpp}"
emdawn_source="$(cd -- "$(dirname -- "$EMDAWN_WEBGPU_SOURCE")" && pwd -P)/$(basename -- "$EMDAWN_WEBGPU_SOURCE")"
[[ -f "$emdawn_source" ]]
mkdir -p "$5"
out="$(cd -- "$5" && pwd -P)"
if [[ "$graph" == "$out" || -e "$out/build.ninja" ]]; then
    echo "Use a fresh output directory distinct from the input graph" >&2
    exit 2
fi
emcc --version
# ANGLE graph stores absolute source/include paths; relocate only the generated
# output directory and keep the original patched source graph read-only.
python3 - "$graph" "$out" "$zlib" <<'PY'
from pathlib import Path
import shutil
import shlex
import sys
graph, out, zlib = map(Path, sys.argv[1:])
shutil.copytree(graph / "include", out / "include")
shutil.copyfile(graph / "webgpu-procs.cpp", out / "webgpu-procs.cpp")
shutil.copyfile(graph / "angle-objects.rsp", out / "angle-objects.rsp")
# The CoreCLR workload already links its own zlib. Do not fetch the
# Emscripten zlib port or introduce a second copy.
ninja = (graph / "build.ninja").read_text().replace(str(graph), str(out))
# Isolate just the two zlib headers. Never add an older SDK sysroot
# globally to a translation unit built with the pinned .NET compiler.
zlib_headers = out / "zlib-headers"
zlib_headers.mkdir()
for name in ("zlib.h", "zconf.h"):
    shutil.copyfile(zlib / name, zlib_headers / name)
ninja = ninja.replace("-sUSE_ZLIB=1", shlex.quote(f"-I{zlib_headers}").replace("$", "$$"))
(out / "build.ninja").write_text(ninja)
PY
# Compile the probe alongside ANGLE, but do not provide a competing main.
cd "$out"
ninja -j "${JOBS:-6}"
emcc -std=c11 -O1 -I "$angle_include" -DEGL_NO_X11 \
    -Dmain=podish_angle_probe_main -c "$root/android/angle-webgpu/host-probe.c" -o host-probe.o
# Emdawn must be compiled using the same compiler as ANGLE and CoreCLR too.
# The caller supplies the pinned Emdawn source path from the original build.
em++ -O1 -DNDEBUG -std=c++20 -fno-exceptions -fno-rtti \
    -I "$dawn/gen/src/emdawnwebgpu/include" -c "$emdawn_source" -o emdawn.o
emar rcs libangle-webgpu.a host-probe.o emdawn.o @angle-objects.rsp
