#!/bin/sh
# Same client, mountpoint and persistent backing as guest-phase.sh, without FUSE.
set -eu
mkdir /data/fuse-backing
mount --bind /data/fuse-backing /mnt/fuse
trap 'umount /mnt/fuse' EXIT
phase=$1
if [ "$phase" = concurrent ]; then
    children=""
    for worker in 0 1 2 3; do
        mkdir "/mnt/fuse/worker-$worker"
        /bin/podish-fuse-client "/mnt/fuse/worker-$worker" stress &
        children="$children $!"
    done
    for child in $children; do wait "$child"; done
    echo 'FUSE_CLIENT_PASS phase=concurrent'
else
    /bin/podish-fuse-client /mnt/fuse "$phase"
fi
sync
umount /mnt/fuse
trap - EXIT
echo 'DIRECT_PHASE_COMPLETE'
