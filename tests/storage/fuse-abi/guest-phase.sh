#!/bin/sh
set -eu
phase=$1
case "$phase" in
    poll|epoll|epoll-edge|epoll-oneshot|clone)
        /bin/podish-fuse-readiness "$phase"
        exit
        ;;
    mt|mt-clone)
        opts="default_permissions,max_threads=4"
        if [ "$phase" = mt-clone ]; then opts="$opts,clone_fd"; fi
        ;;
    *) exit 2;;
esac

/bin/podish-libfuse-mt -f -o "$opts" /mnt/fuse >/tmp/fuse-mt.log 2>&1 &
daemon=$!
mounted() { grep -q ' /mnt/fuse fuse' /proc/mounts; }
cleanup() {
    set +e
    if mounted; then timeout 5 umount /mnt/fuse; fi
    if kill -0 "$daemon" 2>/dev/null; then kill "$daemon" 2>/dev/null; fi
    wait "$daemon" 2>/dev/null
    echo FUSE_MT_LOG_BEGIN
    cat /tmp/fuse-mt.log
    echo FUSE_MT_LOG_END
}
trap cleanup EXIT
for n in $(seq 1 80); do
    if mounted; then break; fi
    kill -0 "$daemon"
    sleep 0.1
done
mounted
echo FUSE_MT_MOUNTED
children=""
for i in 0 1 2 3; do
    cat "/mnt/fuse/file$i" >"/tmp/result-$i" &
    children="$children $!"
done
for child in $children; do wait "$child"; done
for i in 0 1 2 3; do
    test "$(cat "/tmp/result-$i")" = "fixture-$i"
done
timeout 5 umount /mnt/fuse
for n in $(seq 1 30); do
    if ! kill -0 "$daemon" 2>/dev/null; then break; fi
    sleep 0.1
done
if kill -0 "$daemon" 2>/dev/null; then
    echo FUSE_MT_DID_NOT_EXIT
    exit 1
fi
wait "$daemon"
grep -q '^FUSE_MT_INIT ' /tmp/fuse-mt.log
# Confirm callback concurrency, not just that the thread pool was configured.
sed -n 's/^FUSE_MT_CALLBACKS tids=\([0-9]*\) peak=\([0-9]*\) reads=\([0-9]*\)$/\1 \2 \3/p' /tmp/fuse-mt.log >/tmp/fuse-mt-result
read tids peak reads </tmp/fuse-mt-result
test "$tids" -ge 2
test "$peak" -ge 2
test "$reads" -ge 4
# libfuse may silently continue on the original fd after clone failure.
if [ "$phase" = mt-clone ]; then ! grep -q 'continue without -o clone_fd' /tmp/fuse-mt.log; fi
echo "FUSE_MT_PASS $phase tids=$tids peak=$peak reads=$reads"
