#!/usr/bin/env bash
# Test-only native window callbacks; real Bionic, GPU producer and HWC consumer.
set -euo pipefail
if [[ $# != 8 ]]; then
    echo "Usage: $0 CLI_DLL ANDROID_ROOTFS NDK_CLANG MESA_SOURCE GLUE_DIR COMPOSITOR LOG GRALLOC_HAL" >&2
    exit 2
fi
cli=$1; android=$2; cc=$3; mesa=$4; glue=$5/egl; compositor=$6; log=$7; gralloc=$8
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
root="$tmp/root"
runtime=apex/com.android.runtime
mkdir -p "$root/$runtime/bin" "$root/$runtime/lib64/bionic" "$root/system/bin" "$root/system/lib64" "$root/vendor/lib64/egl" "$root/vendor/lib64/hw" "$root/run"
cp "$android/$runtime/bin/linker64" "$root/$runtime/bin/"
cp "$android/$runtime/lib64/bionic/"*.so "$root/$runtime/lib64/bionic/"
ln -s "/$runtime/bin/linker64" "$root/system/bin/linker64"
for lib in libc libdl libm libdl_android; do
    ln -s "/$runtime/lib64/bionic/$lib.so" "$root/system/lib64/$lib.so"
done
cp "$android/system/lib64/liblog.so" "$android/system/lib64/libc++.so" "$root/system/lib64/"
cp "$gralloc" "$root/vendor/lib64/hw/gralloc.podish.so"
cp "$glue/libGLES_podish_host.so" "$root/vendor/lib64/egl/"
touch "$root/vendor/lib64/egl/libGLES_podish_thunks.so"
source="$here/android-window.c"
if [[ ${PODISH_TEST_WRITER:-0} == 1 ]]; then source="$here/android-fbo-writer.c"; fi
"$cc" -O2 -Wall -Wextra -Werror -DPODISH_VK_STOCK_PRESENT \
    -isystem "$mesa/include/android_stub" -I"$repo/graphics/guest/include" -I"$repo/android/hwc" \
    "$source" "$repo/android/hwc/wayland.c" \
    "$glue/libGLES_podish_host.so" "$glue/libGLES_podish_thunks.so" -llog -ldl -pthread -o "$root/probe"
unset PODISH_KOSMICKRISP_LIBRARY
extra=()
if [[ ${PODISH_TEST_READER:-0} == 1 ]]; then
    extra=(-e PODISH_TEST_READER=1)
fi
if [[ ${PODISH_TEST_ES3:-0} == 1 ]]; then extra+=(-e PODISH_TEST_ES3=1); fi
if [[ ${PODISH_TEST_OPAQUE:-0} == 1 ]]; then
    [[ ${PODISH_TEST_ES3:-0} == 1 && ${PODISH_TEST_READER:-0} == 1 ]] ||
        { echo "Opaque window probe requires GLES3 and external-image reader" >&2; exit 2; }
    extra+=(-e PODISH_TEST_OPAQUE=1)
fi
# These historical experiment flags must not be needed for the native path.
unset PODISH_HOST_GL_ANDROID_READER PODISH_HOST_GL_ANDROID_WRITER
export PODISH_SHARED_GPU=1
expected=ANGLE
[[ ${PODISH_HOST_GL_BACKEND:-angle} != zink ]] || expected=zink
"${DOTNET:-dotnet}" "$cli" run --rm --network private --gles --wayland-server --wayland-desktop-size 160x160 \
    --compositor "$compositor" --log-level debug --log-file "$log" --rootfs "$root" \
    -e LD_LIBRARY_PATH=/vendor/lib64/egl -e PODISH_EXPECT_RENDERER="$expected" -e PODISH_EXPECT_RGBA=1 "${extra[@]}" -- /probe
python3 - "$log" "${PODISH_TEST_READER:-0}" "${PODISH_HOST_GL_BACKEND:-angle}" "${PODISH_TEST_WRITER:-0}" "${PODISH_TEST_READER_BASELINE:-0}" <<'PY'
import re, sys
log = open(sys.argv[1]).read()
baseline = sys.argv[5] == "1"
if baseline:
    # Test-only performance comparison against the pre-batching CLI.
    assert sys.argv[2:5] == ["1", "angle", "0"]
else:
    assert "Host GL retirement observer: shared nonblocking poll pump" in log
if sys.argv[4] == "1":
    assert log.count("Host GL writable EGLImage GPU publication 97x63") == 4
    assert log.count("Host GL submitted asynchronous EGLImage GPU publication 97x63") == 4
    assert log.count("Host GL submitted asynchronous queue fence") >= 2
    assert log.count("Host GL submitted asynchronous glFinish queue fence") >= 3
    assert log.count("Composited a Wayland GPU buffer 97x63") == 3
    assert log.count("Host GL imported writable EGLImage 97x63") == 2
    assert "Host GL waiting for shared GPU consumer retirement before EGLImage publication" in log
    assert "Wayland shm to_frame" not in log
    assert "Could not import the GPU buffer" not in log
    print("PASS: actual reader retirement wait and GPU-only FBO presentation")
    sys.exit(0)
assert log.count("Host GL shared GPU transfer ") == 8
assert log.count("Host GL submitted asynchronous shared GPU transfer ") == 8
assert log.count("Composited a Wayland GPU buffer") == 8
assert log.count("Host GL imported shared GPU slot") == 3
assert sum(map(int, re.findall(r"Host GL retired (\d+) shared GPU slot imports", log))) == 3
assert "Could not import the GPU buffer" not in log
assert "Wayland shm to_frame" not in log
assert "failed to retire" not in log
if sys.argv[2] == "1":
    copies = log.count("Host Zink refreshed shared GPU reader publication")
    assert copies == (8 if sys.argv[3] == "zink" else 0), copies
    assert log.count("Host Zink submitted asynchronous shared GPU reader refresh") == copies
    if sys.argv[3] == "angle" and baseline:
        assert log.count("Host GL submitted asynchronous alias reader retirement") == 16 * 32 + 130
        print("PASS: baseline per-draw retirement")
    elif sys.argv[3] == "angle":
        batches = [int(n) for n in re.findall(r"Host GL submitted asynchronous alias reader retirement draws=(\d+)", log)]
        assert sum(batches) == 16 * 32 + 130, batches
        assert max(batches) > 1 and max(batches) <= 64, batches
        assert len(batches) < sum(batches), batches
        assert re.search(r"alias reader retirement .*boundary=deadline", log)
        print(f"PASS: {sum(batches)} alias draws retired by {len(batches)} actual queue fences; largest batch {max(batches)}")
print("PASS: compositor GPU consumption, matching cached import retirement and no shm relay")
PY
