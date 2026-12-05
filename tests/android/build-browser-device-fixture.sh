#!/usr/bin/env bash
# Build a tiny synthetic indexed rootfs (not a full Android image) in OUTPUT.
set -euo pipefail
repo="$(cd "$(dirname "$0")/../.." && pwd)"
cli="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"
mkdir -p "$2"
out="$(cd "$2" && pwd)"
mkdir -p "$out/include/android" "$out/root"
mode="${3:-nonblocking}"
case "$mode" in nonblocking|blocking|exit) ;; *) echo "mode must be nonblocking, blocking or exit" >&2; exit 2;; esac
# Android HWC code logs to liblog; this Linux-musl synthetic init logs to stderr.
cat > "$out/include/android/log.h" <<'HEADER'
#pragma once
#include <stdarg.h>
#include <stdio.h>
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
# On the current browser baseline a blocking Wayland read/poll can remain
# suspended after wl_display.sync even though the server sent all replies.
# A nonblocking synthetic client verifies real pixel delivery independently
# of that guest wait bug. The production HWC is never rewritten.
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
fi
zig cc -target aarch64-linux-musl -static -O2 -pthread "${flags[@]}" \
    -I"$repo/android/hwc" -I"$out/include" \
    "$repo/tests/android/browser-device-shm-probe.c" "$wayland" \
    -o "$out/root/init"
# Use a portable tar header, no host user names/metadata.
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
cd "$out"
dotnet "$cli" import "$out/rootfs.tar" localhost/podish-device-probe:test
# There should be exactly one image created in this isolated fixture workspace.
find "$out/.fiberpod/oci/images" -name image.json -print
