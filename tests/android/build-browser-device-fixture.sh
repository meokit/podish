#!/usr/bin/env bash
# Build a tiny synthetic indexed rootfs (not a full Android image) in OUTPUT.
set -euo pipefail
repo="$(cd "$(dirname "$0")/../.." && pwd)"
cli="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"
mkdir -p "$2"
out="$(cd "$2" && pwd)"
mkdir -p "$out/include/android" "$out/root"
mode="${3:-blocking}"
case "$mode" in nonblocking|blocking|exit|touch|navigation) ;; *) echo "mode must be nonblocking, blocking, exit, touch or navigation" >&2; exit 2;; esac
# Android HWC code logs to liblog; this Linux-musl synthetic init logs to stderr.
cat > "$out/include/android/log.h" <<'HEADER'
#pragma once
#include <stdarg.h>
#include <stdio.h>
#define ANDROID_LOG_DEBUG 3
#define ANDROID_LOG_INFO 4
#define ANDROID_LOG_WARN 5
#define ANDROID_LOG_ERROR 6
static inline int __android_log_print(int prio, const char* tag, const char* format, ...) {
    (void)prio;
    fprintf(stderr, "%s: ", tag);
    va_list args;
    va_start(args, format);
    int n = vfprintf(stderr, format, args);
    va_end(args);
    fputc('\n', stderr);
    return n;
}
HEADER
# Default regression uses the production HWC unchanged (normal blocking I/O).
# The explicit nonblocking mode is only a historical diagnostic for the
# pre-fix browser baseline, which stalled after wl_display.sync.
# It is never used as the fixed-path acceptance gate or in production.
wayland="$repo/android/hwc/wayland.c"
flags=()
if [[ "$mode" == "nonblocking" ]]; then
    python3 - "$wayland" "$out/wayland-test.c" <<'PYCODE'
from pathlib import Path
import sys
source = Path(sys.argv[1]).read_text()
source = source.replace("#include <poll.h>", "#include <poll.h>\n#include <sched.h>")
read = "ssize_t count = read(fd, bytes, size);"
poll = "return poll(&socket, 1, timeout_ms) == 1 && (socket.revents & POLLIN) && read_message(connection.fd, &message) &&"
assert read in source and poll in source, "HWC changed; update synthetic smoke fixture"
source = source.replace(read, """ssize_t count = recv(fd, bytes, size, MSG_DONTWAIT);
        if (count < 0 && (errno == EAGAIN || errno == EWOULDBLOCK)) {
            sched_yield();
            continue;
        }""")
source = source.replace(poll, "return read_message(connection.fd, &message) &&")
Path(sys.argv[2]).write_text(source)
PYCODE
    wayland="$out/wayland-test.c"
elif [[ "$mode" == "exit" ]]; then
    flags+=(-DPODISH_DEVICE_EXIT_ONLY)
elif [[ "$mode" == "touch" ]]; then
    flags+=(-DPODISH_DEVICE_TOUCH)
elif [[ "$mode" == "navigation" ]]; then
    flags+=(-DPODISH_DEVICE_NAVIGATION)
fi
zig cc -target aarch64-linux-musl -static -O2 -pthread "${flags[@]}" \
    -I"$repo/android/hwc" -I"$out/include" \
    "$repo/tests/android/browser-device-shm-probe.c" "$wayland" \
    -o "$out/root/init"
# Use a portable tar header, no host user names/metadata.
python3 - "$out" "$mode" <<'PY'
import sys, pathlib, tarfile, io
out = pathlib.Path(sys.argv[1])
with tarfile.open(out / "rootfs.tar", "w", format=tarfile.USTAR_FORMAT) as tar:
    info = tar.gettarinfo(str(out / "root/init"), arcname="init")
    info.uid = info.gid = info.mtime = 0
    info.uname = info.gname = ""
    with (out / "root/init").open("rb") as source:
        tar.addfile(info, source)
    # Synthetic init directly links the production Wayland HWC client.
    # This fixture-only marker satisfies the product's image preflight;
    # it must never be used as an actual Android HAL.
    marker = b"synthetic Wayland fixture, not an Android HAL"
    info = tarfile.TarInfo("vendor/lib64/hw/hwcomposer.podish.so")
    info.size = len(marker)
    tar.addfile(info, io.BytesIO(marker))
    if sys.argv[2] == "navigation":
        # Exercise the actual per-session Android property override too.
        props = b"qemu.hw.mainkeys=0\nro.build.id=PODISH_TEST\n"
        info = tarfile.TarInfo("system/build.prop")
        info.size = len(props)
        tar.addfile(info, io.BytesIO(props))
PY
cd "$out"
dotnet "$cli" --root "$out/.fiberpod" import "$out/rootfs.tar" localhost/podish-device-probe:test
# Generic tar import does not set the architecture. This fixture is known
# ARM64 (zig target above), so label its test-only metadata for HWC preflight.
python3 - "$out" <<'PYMETA'
import json, pathlib, sys
images = list((pathlib.Path(sys.argv[1]) / ".fiberpod/oci/images").glob("*/image.json"))
assert len(images) == 1
path = images[0]
data = json.loads(path.read_text())
data["Architecture"] = "arm64"
path.write_text(json.dumps(data))
print(path)
PYMETA
