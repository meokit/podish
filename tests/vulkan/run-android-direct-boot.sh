#!/usr/bin/env bash
# Boot a fresh, independent copy of an already prepared stock ReDroid 13
# diagnostic service graph. No fake Binder/property/native-window services.
set -euo pipefail
if [[ $# != 9 ]]; then
    echo "Usage: $0 BASE_BOOT_DIR NEW_SCRATCH CLI_DLL NDK MESA AOSP_HWC_HEADERS KOSMICKRISP_DRIVER COMPOSITOR SPIRV_TOOLS" >&2
    exit 2
fi
base="$(cd "$1" && pwd -P)"
scratch=$2
cli="$(cd "$(dirname "$3")" && pwd -P)/$(basename "$3")"
ndk="$(cd "$4" && pwd -P)"
mesa="$(cd "$5" && pwd -P)"
headers="$(cd "$6" && pwd -P)"
driver="$(cd "$(dirname "$7")" && pwd -P)/$(basename "$7")"
compositor="$(cd "$(dirname "$8")" && pwd -P)/$(basename "$8")"
validator="$(cd "$(dirname "$9")" && pwd -P)/$(basename "$9")"
here="$(cd "$(dirname "$0")" && pwd -P)"
repo="$(cd "$here/../.." && pwd -P)"
if [[ $(uname -s) != Darwin ]]; then echo 'Independent native backing profile currently requires macOS.' >&2; exit 2; fi
probe=${PODISH_ANDROID_BOOT_PROBE:-allocator}
case "$probe" in
    allocator|allocator-present|allocator-orientation|swapchain|swapchain-known|surfacecontrol) ;;
    *) echo "Unknown probe: $probe" >&2; exit 2 ;;
esac
# Never overwrite an existing run or original OCI image.
mkdir "$scratch"
scratch="$(cd "$scratch" && pwd -P)"
trial="$scratch/android-trial"
mkdir -p "$trial/output" "$scratch/android-state/.fiberpod" "$scratch/artifacts" "$scratch/cli"
source_trial="$base/android-trial"
cp "$source_trial/init" "$source_trial/init.rc" "$source_trial/boringssl.rc" "$trial/"
cp -R "$source_trial/services" "$source_trial/fuse-connections" "$trial/"
cp -cR "$base/android-state/.fiberpod/oci" "$scratch/android-state/.fiberpod/"
ditto "$(dirname "$cli")" "$scratch/cli"
if [[ -n ${PODISH_ANDROID_JIT_LIB:-} ]]; then
    cp "$PODISH_ANDROID_JIT_LIB" "$scratch/cli/libfibercpu.dylib"
fi
cli="$scratch/cli/$(basename "$cli")"
"$repo/android/build-gralloc-hal.sh" "$ndk" "$mesa" "$scratch/artifacts"
"$repo/android/build-wayland-hwc.sh" "$ndk" "$headers" "$scratch/artifacts"
cp "$scratch/artifacts/gralloc.podish.so" "$scratch/artifacts/hwcomposer.podish.so" "$trial/services/"
"${PYTHON:-python3}" "$repo/graphics/bridge/generate.py" "$trial/services/vulkan.podish-direct.so" --hal
cc="$ndk/toolchains/llvm/prebuilt/darwin-x86_64/bin/aarch64-linux-android33-clang"
vulkan_headers=()
if [[ -n ${PODISH_VULKAN_HEADERS:-} ]]; then vulkan_headers=(-I "$PODISH_VULKAN_HEADERS"); fi
"$cc" -O2 -Wall -Wextra -Werror "${vulkan_headers[@]}" \
    "$here/android-real-swapchain-probe.c" -lvulkan -lmediandk -landroid -ldl -o "$trial/services/swapchain-probe"
"$cc" -O2 -Wall -Wextra -Werror "${vulkan_headers[@]}" -I "$repo/android/hwc" \
    "$here/android-real-gralloc-service-probe.c" "$repo/android/hwc/wayland.c" \
    -lvulkan -landroid -ldl -llog -o "$trial/services/allocator-gpu-probe"
if [[ "$probe" == surfacecontrol ]]; then
    sdk=${PODISH_ANDROID_SDK:?Android SDK required for SurfaceControl probe}
    d8=${PODISH_ANDROID_D8:?Android D8 executable required for SurfaceControl probe}
    glue=${PODISH_ANDROID_HOST_GL_GLUE:?Host GL Android glue required for the combined Vulkan/Host GL profile}
    mkdir -p "$trial/services/egl-host"
    cp "$glue/libGLES_podish_host.so" "$trial/services/egl-host/"
    touch "$trial/services/egl-host/libGLES_podish_thunks.so"
    mkdir "$scratch/java"
    javac -source 8 -target 8 -cp "$sdk/platforms/android-33/android.jar" -d "$scratch/java" \
        "$here/VulkanSurfaceControlProbe.java"
    "$d8" --min-api 33 --lib "$sdk/platforms/android-33/android.jar" --output "$trial/services/vulkan-sf-probe.jar" \
        "$scratch/java/VulkanSurfaceControlProbe.class"
    "$cc" -O2 -Wall -Wextra -Werror "${vulkan_headers[@]}" -fPIC -shared -DPODISH_VK_SURFACECONTROL \
        "$here/android-real-swapchain-probe.c" -lvulkan -lmediandk -landroid -ldl \
        -o "$trial/services/libpodish-vulkan-orientation.so"
fi
# The old prepared boot snapshot predates the current graphics profile
# patch; replace only its obsolete guest selection, preserving actual services.
"${PYTHON:-python3}" - "$repo" "$trial" "$probe" <<'PY'
from pathlib import Path
import re
import sys
repo, trial, probe = Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3]
patch = (repo/'android/patches/vendor/redroid/0002-podish-graphics-profiles.patch').read_text()
additions = ''.join(line[1:] + '\n' for line in patch.splitlines() if line.startswith('+') and not line.startswith('+++'))
addition = additions[:additions.index('if [ "$(getprop ro.boot.podish_wayland')]
assert 'ro.boot.podish_direct_vulkan' in addition and 'ro.boot.podish_webgpu' in addition
config = trial/'services/gpu_config.sh'
s = config.read_text()
marker = '    echo "use GPU guest mode"\n\n'
assert s.count(marker) == 1 and 'ro.boot.podish_direct_vulkan' not in s
s = re.sub(r'    gralloc=redroid\n    if \[ "\$\(getprop ro.boot.podish_vulkan[^\n]+\n.*?    setprop ro.hardware.gralloc "\$gralloc"\n',
           '    setprop ro.hardware.gralloc redroid\n    setprop ro.hardware.vulkan pastel\n', s, flags=re.S)
assert 'ro.boot.podish_vulkan' not in s
config.write_text(s.replace(marker, marker + addition, 1))
volumes = trial/'services/volumes.txt'
s = volumes.read_text()
old = 'vulkan.podish.so:/vendor/lib64/hw/vulkan.podish.so:ro\n'
assert old in s
s = s.replace(old, 'vulkan.podish-direct.so:/vendor/lib64/hw/vulkan.podish-direct.so:ro\n')
s += 'swapchain-probe:/system/bin/podish-direct-swapchain-probe:ro\nallocator-gpu-probe:/system/bin/podish-direct-allocator-gpu-probe:ro\n'
if probe == 'surfacecontrol':
    s += ('vulkan-sf-probe.jar:/system/framework/vulkan-sf-probe.jar:ro\n'
          'libpodish-vulkan-orientation.so:/system/lib64/libpodish-vulkan-orientation.so:ro\n'
          'egl-host:/vendor/lib64/egl:ro\n')
volumes.write_text(s)
init = trial/'init.rc'
s = init.read_text()
old = 'on property:sys.boot_completed=1\n    start podish_home_probe'
assert old in s
s = s.replace(old, 'on property:hwservicemanager.ready=true && property:init.svc.vendor.gralloc-2-0=running\n    start podish_home_probe')
s = s.replace('on property:init.svc.zygote=running\n    start podish_logcat',
              'on property:init.svc.logd=running\n    start podish_logcat')
init.write_text(s)
commands = {'allocator': 'podish-direct-allocator-gpu-probe',
            'allocator-present': 'podish-direct-allocator-gpu-probe --present',
            'allocator-orientation': 'podish-direct-allocator-gpu-probe --orientation',
            'swapchain': 'podish-direct-swapchain-probe',
            'swapchain-known': 'podish-direct-swapchain-probe --android-guaranteed-rgba8',
            'surfacecontrol': 'sh -c "CLASSPATH=/system/framework/vulkan-sf-probe.jar app_process /system/bin VulkanSurfaceControlProbe"'}
wait_for_surfaceflinger = '''if [ "$(getprop ro.hardware.egl)" != podish_host ] || [ ! -c /dev/podish-gles ]; then
    echo "FAIL: combined Vulkan/Host GL profile not selected"
    echo 1 > "$share/probe.exit"
    exit 1
fi
for i in $(seq 1 45); do
    service check SurfaceFlinger | grep -q "^Service SurfaceFlinger: found$" && break
    sleep 1
done
''' if probe == 'surfacecontrol' else ''
(trial/'output/home-probe.sh').write_text('''#!/system/bin/sh
share=/podish-desktop
exec >> "$share/runner.log" 2>&1
[ ! -f "$share/probe.exit" ] || exit 0
echo "Probe started by actual Android init at $(date)"
getprop ro.hardware.vulkan
getprop ro.hardware.gralloc
getprop ro.hardware.egl
getprop hwservicemanager.ready
getprop init.svc.vendor.gralloc-2-0
ls -l /dev/podish-gpu /dev/podish-vulkan-direct
if [ "$(getprop ro.hardware.vulkan)" != podish-direct ] ||
   [ "$(getprop ro.hardware.gralloc)" != podish ] ||
   [ ! -c /dev/podish-gpu ] || [ ! -c /dev/podish-vulkan-direct ] ||
   [ -e /dev/podish-vulkan ] || [ -e /dev/dri/renderD129 ]; then
    echo "FAIL: direct profile not selected or retired virtual GPU device present"
    echo 1 > "$share/probe.exit"
    exit 1
fi
echo "PASS: actual direct profile selected, no retired virtual GPU devices"
''' + wait_for_surfaceflinger + '''timeout 45 /system/bin/''' + commands[probe] + '''
rc=$?
echo "$rc" > "$share/probe.exit"
echo "probe exit=$rc"
''')
PY
# All guest state and writable output paths are under this new scratch.
options=()
while IFS= read -r volume; do
    [[ -n "$volume" ]] || continue
    filename=$(basename "${volume%%:*}")
    options+=(--volume "$trial/services/$filename:${volume#*:}")
done < "$trial/services/volumes.txt"
cpu=()
if [[ -n ${PODISH_ANDROID_CPU_OPT-JitMode=exact} ]]; then cpu=(--cpu-opt "${PODISH_ANDROID_CPU_OPT-JitMode=exact}"); fi
host_gl=()
host_gl_boot=()
if [[ "$probe" == surfacecontrol ]]; then
    # Production Native Vulkan combines the Vulkan app producer with the
    # independent Host GL SurfaceFlinger consumer. Do not use guest ANGLE.
    host_gl=(--gles)
    host_gl_boot=(androidboot.podish_host_gl=1)
fi
export PODISH_DIRECT_VULKAN_HAL=1 PODISH_DIRECT_VULKAN_NATIVE_BUFFER=1
export PODISH_KOSMICKRISP_LIBRARY="$driver" PODISH_DIRECT_VULKAN_SPIRV_TOOLS_LIBRARY="$validator"
cd "$scratch/android-state"
# The SurfaceControl test must show actual correct pixels, not just a
# successful vkQueuePresentKHR. Capture the exact CLI process's window.
command=("${DOTNET:-dotnet}" "$cli" --root "$scratch/android-state/.fiberpod")
capture_pid=
if [[ "$probe" == surfacecontrol ]]; then
    swiftc "$repo/tests/gles/surfaceflinger-window.swift" -o "$scratch/window-id"
    command=(bash -c 'echo "$$" > "$1"; shift; exec "$@"' capture "$scratch/cli.pid" "${command[@]}")
    (
        for ((i=0; i<${PODISH_ANDROID_BOOT_TIMEOUT:-180}*5; ++i)); do
            if grep -q 'READY: SurfaceControl Vulkan orientation screenshot' "$trial/output/runner.log" 2>/dev/null; then
                sleep 0.7
                pid=$(cat "$scratch/cli.pid")
                window=$("$scratch/window-id" "$pid") || exit 1
                screencapture -x -o -l "$window" "$trial/output/surfacecontrol.png"
                exit
            fi
            [[ ! -f "$trial/output/probe.exit" ]] || exit 1
            sleep 0.2
        done
        exit 1
    ) &
    capture_pid=$!
fi
# The root service graph stays live for diagnostics/screenshot. The probe's
# exit code is recorded independently under android-trial/output/probe.exit.
set +e
gtimeout "${PODISH_ANDROID_BOOT_TIMEOUT:-180}s" "${command[@]}" \
    --log-level "${PODISH_ANDROID_LOG_LEVEL:-info}" --log-file "$trial/engine.log" \
    run --rm --android-binder --network private --fs-backend overlay-tmpfs "${cpu[@]}" \
    "${host_gl[@]}" --wayland-server --wayland-desktop-size 540x320 --compositor "$compositor" \
    -v "$trial/init:/system/bin/init:ro" -v "$trial/init.rc:/system/etc/init/hw/init.rc:ro" \
    -v "$trial/boringssl.rc:/vendor/etc/init/boringssl_self_test.rc:ro" \
    -v "$trial/fuse-connections:/sys/fs/fuse/connections:ro" -v "$trial/output:/podish-desktop" "${options[@]}" \
    "${PODISH_ANDROID_BOOT_IMAGE:-localhost/podish-redroid13:stock}" /init \
    androidboot.hardware=redroid androidboot.podish=1 androidboot.use_memfd=1 \
    androidboot.redroid_gpu_mode=guest androidboot.redroid_width=540 androidboot.redroid_height=320 \
    androidboot.redroid_dpi=120 androidboot.redroid_fps=60 androidboot.podish_direct_vulkan=1 androidboot.podish_wayland=1 "${host_gl_boot[@]}"

boot_status=$?
set -e
if [[ -n "$capture_pid" ]]; then
    if ! wait "$capture_pid"; then
        echo 'FAIL: could not capture the actual SurfaceControl Vulkan frame' >&2
        exit 1
    fi
    "${PYTHON:-python3}" "$here/check-native-orientation-screen.py" --surfacecontrol \
        "$trial/output/surfacecontrol.png"
fi
if [[ -f "$trial/output/probe.exit" ]]; then
    # The guest probe reports its own result after actual service/graphics
    # work. Keep it distinct from the outer observation-window timeout.
    read -r probe_status < "$trial/output/probe.exit"
    if [[ "$probe_status" =~ ^[0-9]+$ && "$probe_status" -le 255 ]]; then
        echo "Android direct probe exit=$probe_status: $trial/output/runner.log"
        exit "$probe_status"
    fi
fi
exit "$boot_status"
