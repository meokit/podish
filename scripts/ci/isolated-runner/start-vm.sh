#!/bin/bash
# Host-operator launcher. Install alongside vm-entrypoint.sh under config/
# in a dedicated VM root. There is no Docker socket mount into the VM.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P)"
name=andish-ci-vm
network=andish-ci-vm-net
test -f "$root/vm/disk.qcow2"
test -f "$root/vm/seed.iso"
test -s "$root/config/launcher-image-id"
image=$(cat "$root/config/launcher-image-id")
[[ "$image" =~ ^sha256:[0-9a-f]{64}$ ]]
test "$(docker image inspect "$image" --format '{{.Id}}')" = "$image"
if docker container inspect "$name" >/dev/null 2>&1; then
  [[ "$(docker inspect "$name" --format '{{.State.Status}}')" = exited ]]
  [[ "$(docker inspect "$name" --format '{{index .Config.Labels "org.meokit.andish.vm"}}')" = isolated-ci ]]
  docker rm "$name" >/dev/null
fi
docker network inspect "$network" >/dev/null 2>&1 || docker network create "$network" >/dev/null
exec docker run -d --name "$name" --label org.meokit.andish.vm=isolated-ci \
  --network "$network" --device /dev/kvm --cap-drop ALL \
  --cap-add NET_ADMIN --cap-add SETUID --cap-add SETGID --cap-add SETPCAP \
  --security-opt no-new-privileges:true --read-only \
  --tmpfs /tmp:rw,noexec,nosuid,nodev,size=64m --tmpfs /run:rw,noexec,nosuid,nodev,size=32m \
  --memory 90g --cpus 28 --pids-limit 4096 \
  --mount "type=bind,source=$root/vm,target=/vm" \
  --publish 127.0.0.1:22242:2222 \
  -e "VM_UID=$(id -u)" -e "VM_GID=$(id -g)" -e VM_CPUS=24 -e VM_MEMORY=80G "$image"
