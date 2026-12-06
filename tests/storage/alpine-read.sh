#!/bin/sh
# Execute in a separate process or worker with the same data volume.
set -eu
test -f /etc/alpine-release
test "$(cat /data/persist/file)" = podish-persistent-alpine
test "$(cat /data/persist/renamed)" = podish-persistent-alpine
test "$(cat /data/persist/sym)" = podish-persistent-alpine
test "$(readlink /data/persist/sym)" = file
test "$(stat -c '%i' /data/persist/file)" = "$(stat -c '%i' /data/persist/renamed)"
test "$(stat -c '%h' /data/persist/file)" = 2
test "$(stat -c '%a:%u:%g' /data/persist/file)" = 640:1234:2345
test ! -e /data/persist/hard
test ! -e /data/persist/unlinked
test ! -e /tmp/storage-transient
test ! -e /etc/storage-should-be-readonly
echo 'ALPINE_STORAGE_READ_PASS'
