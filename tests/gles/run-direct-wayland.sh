#!/usr/bin/env bash
# Real guest Wayland loader and GPU compositor, independent shared backing.
set -euo pipefail
if [[ $# != 5 ]]; then
    echo "Usage: $0 CLI_DLL I386_GLIBC_ROOTFS ZINK_FRAMEWORK KOSMICKRISP_LIBRARY COMPOSITOR_FRAMEWORK
       $0 CLI_DLL I386_GLIBC_ROOTFS ANGLE_DIR - COMPOSITOR_FRAMEWORK" >&2
    exit 2
fi
cli=$1; root=$2; zink=$3; driver=$4; compositor=$5
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
logs=${PODISH_GLES_LOG_DIR:-$(mktemp -d)}
mkdir -p "$logs"
logs=$(cd "$logs" && pwd)
glue=${PODISH_GLES_GUEST_DIR:-"$logs/glue"}
if [[ ! -f "$glue/libEGL.so.1" ]]; then
    "$repo/graphics/build-generated-glue.sh" "$glue"
fi
cc=("${ZIG:-zig}" cc -target x86-linux-gnu.2.11 -O2 -Wall -Wextra -Werror)
"${cc[@]}" -I"$repo/graphics/guest/include" -I"$root/usr/include" "$here/direct-wayland.c" \
    -L"$glue" -L"$root/usr/lib/i386-linux-gnu" -lEGL -lGLESv2 -lwayland-client -lwayland-egl -pthread \
    -o "$root/podish-direct-wayland-probe"
if [[ $driver == - ]]; then
    export PODISH_HOST_GL_BACKEND=angle PODISH_ANGLE_DIR="$zink"
    expected=ANGLE
else
    export PODISH_HOST_GL_BACKEND=zink PODISH_HOST_ZINK_LIBRARY="$zink" PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY="$driver"
    expected=zink
fi
export PODISH_GLES_GUEST_DIR="$glue" PODISH_SHARED_GPU=1
unset PODISH_KOSMICKRISP_LIBRARY
run=("${DOTNET:-dotnet}" "$cli" run --rm --network private --gles --wayland-server
      --compositor "$compositor" --log-level debug --rootfs "$root")
"${run[@]}" --wayland-desktop-size 160x160 --log-file "$logs/probe-engine.log" \
    -e PODISH_EXPECT_RENDERER="$expected" -e PODISH_TEST_GLES_VERSION="${PODISH_GLES_VERSION:-2}" -- /podish-direct-wayland-probe >"$logs/probe.log" 2>&1
grep 'PASS: real Wayland GLES window' "$logs/probe.log"
python3 - "$logs/probe-engine.log" <<'PY'
import re, sys
log = open(sys.argv[1]).read()
assert log.count("Host GL shared GPU transfer ") == 8
assert log.count("Host GL submitted asynchronous shared GPU transfer ") == 8
assert log.count("Composited a Wayland GPU buffer") == 8
assert "Could not import the GPU buffer" not in log
assert "Wayland shm to_frame" not in log
assert "failed to retire" not in log
imports = log.count("Host GL imported shared GPU slot")
assert 2 <= imports <= 6, imports
retired = sum(map(int, re.findall(r"Host GL retired (\d+) shared GPU slot imports", log)))
assert retired == imports, (retired, imports)
print(f"PASS: 8 transfers, 8 GPU compositions, {imports} persistent imports retired")
PY
if [[ ${PODISH_GLES_EPOCH_TESTS:-0} == 1 ]]; then
    for mode in wait cancel; do
        "${run[@]}" --wayland-desktop-size 160x160 --log-file "$logs/epoch-$mode-engine.log" \
            -e PODISH_EXPECT_RENDERER="$expected" -e PODISH_TEST_GPU_EPOCH="$mode" -- /podish-direct-wayland-probe \
            >"$logs/epoch-$mode.log" 2>&1
        grep "PASS: shared GPU epoch $mode" "$logs/epoch-$mode.log"
        python3 - "$logs/epoch-$mode-engine.log" "$mode" <<'PY'
import sys
log = open(sys.argv[1]).read()
assert log.count("Host GL waiting for shared GPU consumer retirement") >= (2 if sys.argv[2] == "cancel" else 1)
assert log.count("Host GL shared GPU transfer ") == 2
assert log.count("Composited a Wayland GPU buffer") == 1
# Reader must actually have reached the native compositor, then the
# detach's empty output must be submitted before the second copy.
composited = log.index("Composited a Wayland GPU buffer")
detached = log.index("Wayland SDL host presented surfaces=0", composited)
assert detached < log.rindex("Host GL shared GPU transfer ")
assert log.count("Host GL imported shared GPU slot") == 1
assert "Host GL retired 1 shared GPU slot imports" in log
assert "failed to retire" not in log and "Could not import the GPU buffer" not in log
print("PASS: host write reservation waited without copying until real reader retirement")
PY
    done
fi
if [[ ${PODISH_GLES_WESTON:-0} == 1 ]]; then
    # Unmodified distro application. timeout may report 124 on requested stop.
    status=0
    "${run[@]}" --wayland-desktop-size 320x240 --log-file "$logs/weston-engine.log" \
        -- /usr/bin/timeout 3s /usr/bin/weston-simple-egl >"$logs/weston.log" 2>&1 || status=$?
    [[ $status == 0 || $status == 124 ]]
    python3 - "$logs/weston-engine.log" <<'PY'
import re, sys
log = open(sys.argv[1]).read()
copies = log.count("Host GL shared GPU transfer ")
compositions = log.count("Composited a Wayland GPU buffer")
imports = log.count("Host GL imported shared GPU slot")
retired = sum(map(int, re.findall(r"Host GL retired (\d+) shared GPU slot imports", log)))
assert copies >= 10 and compositions >= 10, (copies, compositions)
assert 1 <= imports <= 3 and retired == imports
assert "Could not import the GPU buffer" not in log and "failed to retire" not in log
print(f"PASS: stock Weston, {copies} transfers, {compositions} GPU compositions, {imports} persistent imports retired")
PY
fi
echo "Logs: $logs"
