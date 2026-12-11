#!/bin/bash
# This process is in the launcher container's own network namespace.
# It never configures host firewall, Docker or KVM settings.
set -euo pipefail
: "${VM_UID:?VM owner UID required}"
: "${VM_GID:?VM owner GID required}"
: "${VM_CPUS:=24}"
: "${VM_MEMORY:=80G}"
[[ "$VM_UID" =~ ^[1-9][0-9]*$ && "$VM_GID" =~ ^[1-9][0-9]*$ ]]
[[ "$VM_CPUS" =~ ^[1-9][0-9]*$ && "$VM_MEMORY" =~ ^[1-9][0-9]*G$ ]]
echo "Installing isolated guest network policy."

# Fail closed before launching QEMU: its user-mode NAT creates sockets in
# THIS namespace. It must not route to the host's LAN, Tailnet, Docker
# gateway, link-local metadata or other internal networks.
gateway=$(ip -4 route show default | awk 'NR==1 {print $3}')
test -n "$gateway"
iptables -w -P INPUT DROP
iptables -w -P OUTPUT DROP
iptables -w -P FORWARD DROP
iptables -w -A INPUT -i lo -j ACCEPT
iptables -w -A OUTPUT -o lo -j ACCEPT
iptables -w -A INPUT -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT
iptables -w -A OUTPUT -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT
# Host-only SSH forwarding (the outer container port is published on host
# 127.0.0.1 only). No other incoming port is exposed.
iptables -w -A INPUT -s "$gateway" -p tcp --dport 2222 -j ACCEPT
for prefix in 0.0.0.0/8 10.0.0.0/8 100.64.0.0/10 127.0.0.0/8 169.254.0.0/16 \
  172.16.0.0/12 192.0.0.0/24 192.0.2.0/24 192.168.0.0/16 198.18.0.0/15 \
  198.51.100.0/24 203.0.113.0/24 224.0.0.0/4 240.0.0.0/4; do
    iptables -w -A OUTPUT -d "$prefix" -j REJECT
done
# Public HTTPS/HTTP only. Source caches and any private SOCKS downloads
# are staged by the trusted host operator BEFORE runner registration.
iptables -w -A OUTPUT -p tcp -m multiport --dports 80,443 -j ACCEPT
# The guest IPv6 interface is disabled explicitly. Drop IPv6 in the
# launcher too; if ip6tables is unavailable in the kernel, fail closed.
ip6tables -w -P INPUT DROP
ip6tables -w -P OUTPUT DROP
ip6tables -w -P FORWARD DROP
echo "Andish VM egress policy installed; QEMU starting without elevated capabilities."

kvm_gid=$(stat -c %g /dev/kvm)
export HOME=/tmp
exec setpriv --reuid "$VM_UID" --regid "$VM_GID" --groups "$kvm_gid" \
  --no-new-privs --bounding-set=-all --inh-caps=-all --ambient-caps=-all \
  qemu-system-x86_64 -machine q35,accel=kvm -cpu host \
    -smp "$VM_CPUS" -m "$VM_MEMORY" \
    -drive file=/vm/disk.qcow2,if=virtio,format=qcow2,cache=none,discard=unmap \
    -drive file=/vm/seed.iso,if=virtio,format=raw,readonly=on \
    -netdev user,id=ci,ipv6=off,hostfwd=tcp:0.0.0.0:2222-:22 \
    -device virtio-net-pci,netdev=ci \
    -display none -monitor none -serial stdio -no-reboot
