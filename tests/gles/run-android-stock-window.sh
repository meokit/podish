#!/usr/bin/env bash
# Real stock Android 13 service graph in a private copy of an existing
# prepared boot fixture; the probe uses stock EGL/GLES and BufferQueue.
set -euo pipefail
if [[ $# != 8 ]]; then
    echo "Usage: $0 BASE_BOOT_DIR NEW_SCRATCH CLI_DLL NDK GLUE_DIR GRALLOC_HAL HWC_HAL COMPOSITOR" >&2
    exit 2
fi
base=$(cd "$1" && pwd -P); scratch=$2; cli=$3; ndk=$4; glue=$5/egl; gralloc=$6; hwc=$7; compositor=$8
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
[[ $(uname -s) == Darwin ]] || { echo "Native shared Host GL requires macOS" >&2; exit 2; }
# No writable access to the original rootfs/OCI or service files.
mkdir "$scratch"
scratch=$(cd "$scratch" && pwd -P); trial="$scratch/android-trial"
mkdir -p "$trial/output" "$scratch/android-state/.fiberpod" "$scratch/cli"
cp "$base/android-trial/init" "$base/android-trial/init.rc" "$base/android-trial/boringssl.rc" "$trial/"
cp -R "$base/android-trial/services" "$base/android-trial/fuse-connections" "$trial/"
cp -cR "$base/android-state/.fiberpod/oci" "$scratch/android-state/.fiberpod/"
ditto "$(dirname "$cli")" "$scratch/cli"
cli="$scratch/cli/$(basename "$cli")"
cp "$gralloc" "$trial/services/gralloc.podish.so"
cp "$hwc" "$trial/services/hwcomposer.podish.so"
mkdir -p "$trial/services/egl-host"
cp "$glue/libGLES_podish_host.so" "$trial/services/egl-host/"
# Mount the EGL directory, not an individual placeholder file mount: the
# host overmounts this regular dependency with its embedded generated ELF.
touch "$trial/services/egl-host/libGLES_podish_thunks.so"
if [[ -n ${PODISH_ANDROID_SF_PROBE_JAR:-} ]]; then
    cp "$PODISH_ANDROID_SF_PROBE_JAR" "$trial/services/podish-sf-probe.jar"
fi
cc="$ndk/toolchains/llvm/prebuilt/darwin-x86_64/bin/aarch64-linux-android33-clang"
"$cc" -O2 -Wall -Wextra -Werror -DPODISH_VK_STOCK_PRESENT -I"$repo/android/hwc" \
    "$here/android-stock-window.c" "$repo/android/hwc/wayland.c" \
    -lEGL -lGLESv2 -lmediandk -landroid -ldl -llog -o "$trial/services/host-gl-window-probe"
"${PYTHON:-python3}" - "$repo" "$trial" <<'PY'
from pathlib import Path
import sys
repo, trial = Path(sys.argv[1]), Path(sys.argv[2])
config = trial/'services/gpu_config.sh'
s = config.read_text()
marker = '    echo "use GPU guest mode"\n\n'
assert s.count(marker) == 1
if 'ro.boot.podish_host_gl' not in s:
    patch = (repo/'android/patches/vendor/redroid/0002-podish-graphics-profiles.patch').read_text()
    additions = ''.join(line[1:] + '\n' for line in patch.splitlines() if line.startswith('+') and not line.startswith('+++'))
    branch = additions[additions.index('    # Explicit native Host GL profile'):
                       additions.index('    # Explicit direct Vulkan profile')]
    s = s.replace(marker, marker + branch, 1)
config.write_text(s)
vol = trial/'services/volumes.txt'
s = vol.read_text()
s = '\n'.join(line for line in s.splitlines() if not any(t in line for t in (
    ':/vendor/lib64/hw/vulkan.podish', ':/vendor/lib64/egl', ':/system/bin/podish-host-gl-window-probe',
    ':/system/framework/podish-sf-probe.jar'))) + '\n'
s += 'egl-host:/vendor/lib64/egl:ro\nhost-gl-window-probe:/system/bin/podish-host-gl-window-probe:ro\n'
if (trial/'services/podish-sf-probe.jar').is_file():
    s += 'podish-sf-probe.jar:/system/framework/podish-sf-probe.jar:ro\n'
vol.write_text(s)
init = trial/'init.rc'
s = init.read_text().replace('on property:init.svc.zygote=running\n    start podish_logcat',
                             'on property:init.svc.logd=running\n    start podish_logcat')
s = s.replace('on property:sys.boot_completed=1\n    start podish_home_probe',
              'on property:hwservicemanager.ready=true && property:init.svc.vendor.gralloc-2-0=running\n    start podish_home_probe')
init.write_text(s)
(trial/'output/home-probe.sh').write_text('''#!/system/bin/sh
exec >> /podish-desktop/runner.log 2>&1
[ ! -f /podish-desktop/probe.exit ] || exit 0
echo "Probe started by actual init $(date)"
getprop ro.hardware.egl
getprop ro.hardware.gralloc
getprop ro.hardware.hwcomposer
if [ "$(getprop ro.hardware.egl)" != podish_host ] ||
   [ "$(getprop ro.hardware.gralloc)" != podish ] ||
   [ "$(getprop ro.hardware.hwcomposer)" != podish ] ||
   [ ! -c /dev/podish-gles ] || [ ! -c /dev/podish-gpu ] ||
   [ -e /dev/podish-vulkan ] || [ -e /dev/dri/renderD129 ]; then
    echo "FAIL: Host GL profile or shared backing not selected"
    echo 1 > /podish-desktop/probe.exit
    exit 1
fi
for i in $(seq 1 45); do
    if service check SurfaceFlinger | grep -q "^Service SurfaceFlinger: found$"; then
        echo "PASS: actual SurfaceFlinger registered"
        timeout 45 /system/bin/podish-host-gl-window-probe
        rc=$?
        if [ "$rc" = 0 ] && [ -f /system/framework/podish-sf-probe.jar ]; then
            CLASSPATH=/system/framework/podish-sf-probe.jar timeout 45 /system/bin/app_process /system/bin SurfaceFlingerProbe
            rc=$?
        fi
        echo "$rc" > /podish-desktop/probe.exit
        exit "$rc"
    fi
    sleep 2
done
echo "FAIL: SurfaceFlinger did not register"
echo 1 > /podish-desktop/probe.exit
''')
PY
options=()
while IFS= read -r volume; do
    [[ -n "$volume" ]] || continue
    filename=$(basename "${volume%%:*}")
    options+=(--volume "$trial/services/$filename:${volume#*:}")
done < "$trial/services/volumes.txt"
export PODISH_SHARED_GPU=1
unset PODISH_HOST_GL_ANDROID_READER PODISH_HOST_GL_ANDROID_WRITER
unset PODISH_KOSMICKRISP_LIBRARY PODISH_DIRECT_VULKAN_HAL PODISH_DIRECT_VULKAN_NATIVE_BUFFER
cd "$scratch/android-state"
capture_pid=
if [[ ${PODISH_ANDROID_SF_SCREENSHOT:-0} == 1 ]]; then
    [[ -n ${PODISH_ANDROID_SF_PROBE_JAR:-} ]] || { echo "Screenshot requires the SurfaceFlinger probe JAR" >&2; exit 2; }
    swiftc "$here/surfaceflinger-window.swift" -o "$scratch/surfaceflinger-window"
    (
        for ((i=0; i<${PODISH_ANDROID_BOOT_TIMEOUT:-120}*5; ++i)); do
            if grep -q 'PASS: SurfaceControl GPU frame 8' "$trial/output/runner.log" 2>/dev/null; then
                sleep 0.7
                pid=$(ps -axo pid,args | awk -v pat="$cli" 'index($0,pat) && $0 !~ /awk|gtimeout/ && !found++ {print $1}')
                [[ -n "$pid" ]] || exit 1
                window=$("$scratch/surfaceflinger-window" "$pid") || exit 1
                screencapture -x -o -l "$window" "$trial/output/surfaceflinger.png"
                exit
            fi
            sleep 0.2
        done
        exit 1
    ) &
    capture_pid=$!
fi
set +e
gtimeout "${PODISH_ANDROID_BOOT_TIMEOUT:-120}s" "${DOTNET:-dotnet}" "$cli" \
    --root "$scratch/android-state/.fiberpod" --log-level "${PODISH_ANDROID_LOG_LEVEL:-debug}" --log-file "$trial/engine.log" \
    run --rm --android-binder --network private --fs-backend overlay-tmpfs \
    --cpu-opt "${PODISH_ANDROID_CPU_OPT:-JitMode=exact}" --gles --wayland-server \
    --wayland-desktop-size 540x320 --compositor "$compositor" \
    -v "$trial/init:/system/bin/init:ro" -v "$trial/init.rc:/system/etc/init/hw/init.rc:ro" \
    -v "$trial/boringssl.rc:/vendor/etc/init/boringssl_self_test.rc:ro" \
    -v "$trial/fuse-connections:/sys/fs/fuse/connections:ro" -v "$trial/output:/podish-desktop" "${options[@]}" \
    "${PODISH_ANDROID_BOOT_IMAGE:-localhost/podish-redroid13:stock}" /init \
    androidboot.hardware=redroid androidboot.podish=1 androidboot.use_memfd=1 \
    androidboot.redroid_gpu_mode=guest androidboot.redroid_width=540 androidboot.redroid_height=320 \
    androidboot.redroid_dpi=120 androidboot.redroid_fps=60 androidboot.podish_host_gl=1 androidboot.podish_wayland=1 \
    >"$trial/boot.out" 2>&1
boot_status=$?
set -e
if [[ -n "$capture_pid" ]]; then
    if ! wait "$capture_pid"; then
        echo "FAIL: could not capture the actual Podish test window" >&2
        exit 1
    fi
    "${PYTHON:-python3}" "$here/check-surfaceflinger-screen.py" "$trial/output/surfaceflinger.png"
fi
if [[ -f "$trial/output/probe.exit" ]]; then
    cat "$trial/output/runner.log"
    read -r probe_status < "$trial/output/probe.exit"
    if [[ "$probe_status" == 0 ]]; then
        "${PYTHON:-python3}" - "$trial/engine.log" "$trial/output/logcat.txt" "${PODISH_HOST_GL_BACKEND:-angle}" "${PODISH_ANDROID_SF_PROBE_JAR:-}" <<'PY_CHECK'
import re, sys
log, android = (open(path).read() for path in sys.argv[1:3])
assert log.count("Host GL shared GPU transfer 97x63") == 6
assert log.count("Host GL submitted asynchronous shared GPU transfer 97x63") == 6
assert log.count("Composited a Wayland GPU buffer 97x63") == 6
imports = log.count("Host GL imported shared GPU slot 97x63")
readers = log.count("Host GL imported shared GPU reader 97x63")
assert 2 <= imports <= 5 and readers == imports, (imports, readers)
assert log.count("Host GL retired shared GPU reader 97x63") == readers
assert len(re.findall(r"Host Zink refreshed shared GPU reader publication \d+ 97x63", log)) == (6 if sys.argv[3] == "zink" else 0)
assert "Could not import the GPU buffer" not in log
assert "Wayland shm to_frame" not in log
assert "shader cache generated - 64 shaders" in android
assert "Error while compiling shader" not in android and "Error while linking shaders" not in android
print("PASS: real RenderEngine shader cache, six GPU transfers/compositions, reused producer and reader imports")
if sys.argv[4]:
    assert log.count("Host GL shared GPU transfer 540x320") >= 8
    assert log.count("Host GL writable EGLImage GPU publication 540x320") >= 8
    assert log.count("Host GL submitted asynchronous EGLImage GPU publication 540x320") >= 8
    assert log.count("Host GL submitted asynchronous shared GPU transfer 540x320") >= 8
    assert log.count("Composited a Wayland GPU buffer 540x320") >= 8
    imports = log.count("Host GL imported writable EGLImage 540x320")
    assert 2 <= imports <= 5, imports
    assert "GL error" not in android and "Failed to flush RenderEngine commands" not in android
    assert "failed to create EGL native fence sync" not in android
    print("PASS: stock SurfaceFlinger FBO GPU publication, reused imports and actual HWC GPU composition")
PY_CHECK
        exit 0
    fi
    [[ "$probe_status" =~ ^[0-9]+$ && "$probe_status" -le 255 ]] && exit "$probe_status"
fi
exit "$boot_status"
