#!/bin/sh
# One bounded phase against real Alpine libfuse3. Backing is a fresh data volume.
set -eu
phase=$1
test -c /dev/fuse
test -d /mnt/fuse
mkdir /data/fuse-backing
daemon=/bin/podish-libfuse-daemon
"$daemon" -f -s -o default_permissions,allow_other /mnt/fuse >/tmp/podish-fuse-daemon.log 2>&1 &
daemon_pid=$!
mounted() { grep -q ' /mnt/fuse fuse' /proc/mounts; }
cleanup() {
    set +e
    if mounted; then timeout 5 umount /mnt/fuse; fi
    if kill -0 "$daemon_pid" 2>/dev/null; then kill "$daemon_pid" 2>/dev/null; fi
    wait "$daemon_pid" 2>/dev/null
    echo 'LIBFUSE_DAEMON_LOG_BEGIN'
    cat /tmp/podish-fuse-daemon.log
    echo 'LIBFUSE_DAEMON_LOG_END'
}
trap cleanup EXIT
for n in $(seq 1 80); do
    if mounted; then break; fi
    if ! kill -0 "$daemon_pid" 2>/dev/null; then
        echo 'FUSE_DAEMON_EXITED_BEFORE_MOUNT'
        exit 1
    fi
    sleep 0.1
done
mounted
echo 'FUSE_ACTUAL_MOUNT_OK'
/bin/podish-fuse-client /mnt/fuse "$phase"
sync
timeout 5 umount /mnt/fuse
echo 'FUSE_UNMOUNT_OK'
# FUSE daemon should leave its session loop on unmount.
for n in $(seq 1 30); do
    if ! kill -0 "$daemon_pid" 2>/dev/null; then break; fi
    sleep 0.1
done
if kill -0 "$daemon_pid" 2>/dev/null; then
    echo 'FUSE_DAEMON_DID_NOT_EXIT'
    exit 1
fi
wait "$daemon_pid"
echo 'FUSE_PHASE_COMPLETE'
