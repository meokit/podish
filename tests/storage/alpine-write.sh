#!/bin/sh
# This script executes in a real Alpine guest. The mount graph is provided by
# the host test runner; persistent /data must start empty.
set -eu
test -f /etc/alpine-release
if touch /etc/storage-should-be-readonly 2>/dev/null; then
    echo 'FAIL: system root writable'
    exit 1
fi
test ! -e /data/persist
mkdir /data/persist
printf 'podish-persistent-alpine\n' > /data/persist/file
ln /data/persist/file /data/persist/hard
ln -s file /data/persist/sym
chmod 640 /data/persist/file
chown 1234:2345 /data/persist/file
mv /data/persist/hard /data/persist/renamed
# Unlink while an FD is held; the bytes must remain readable through that FD.
printf 'held-fd\n' > /data/persist/unlinked
exec 9</data/persist/unlinked
rm /data/persist/unlinked
read -r held <&9
test "$held" = held-fd
exec 9<&-
mkdir -p /tmp
printf 'temporary\n' > /tmp/storage-transient
sync
echo 'ALPINE_STORAGE_WRITE_PASS'
