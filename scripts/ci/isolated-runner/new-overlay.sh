#!/bin/bash
# Create a fresh one-job VM disk from the unregistered, validated base.
# Preserve any prior overlay rather than silently discarding its artifacts.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
if docker container inspect andish-ci-vm >/dev/null 2>&1; then
  test "$(docker inspect andish-ci-vm --format '{{.State.Status}}')" = exited
fi
test -f "$root/vm/prepared.qcow2"
test ! -w "$root/vm/prepared.qcow2"
image=$(cat "$root/config/launcher-image-id")
[[ "$image" =~ ^sha256:[0-9a-f]{64}$ ]]
test "$(docker image inspect "$image" --format '{{.Id}}')" = "$image"
fresh="disk.new.$$.qcow2"
test ! -e "$root/vm/$fresh"
docker run --rm --network none --user "$(id -u):$(id -g)" \
  --mount "type=bind,source=$root/vm,target=/vm" --entrypoint qemu-img \
  "$image" create -f qcow2 -F qcow2 -b /vm/prepared.qcow2 "/vm/$fresh"
if [ -e "$root/vm/disk.qcow2" ]; then
  old="disk.used.$(date -u +%Y%m%dT%H%M%SZ).qcow2"
  test ! -e "$root/vm/$old"
  mv "$root/vm/disk.qcow2" "$root/vm/$old"
  echo "Archived prior overlay: $old"
fi
mv "$root/vm/$fresh" "$root/vm/disk.qcow2"
