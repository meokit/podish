#!/usr/bin/env bash
# Export matching Android ext4 images without extracting them on the host FS.
# Run as root on Linux with loop mounts available (e.g. a privileged builder).
set -euo pipefail
if [[ $# != 2 && $# != 3 ]] || [[ $# == 3 && $3 != --round2 && $3 != --round2-nfc ]]; then
    echo "Usage: $0 <built-product-directory> <new-artifact-directory> [--round2|--round2-nfc]" >&2
    exit 2
fi
[[ $(uname -s) == Linux && $(id -u) == 0 ]]
script_dir=$(cd "$(dirname "$0")" && pwd)
product=$(cd "$1" && pwd)
output=$(realpath -m "$2")
[[ ! -e "$output" ]] || { echo 'Artifact directory already exists' >&2; exit 1; }
mtr=$(mktemp -d)
cleanup() {
    for part in vendor system; do
        if mountpoint -q "$mtr/$part"; then umount "$mtr/$part"; fi
    done
    rmdir "$mtr/vendor" "$mtr/system" "$mtr"
}
trap cleanup EXIT
mkdir "$mtr/system" "$mtr/vendor"
mkdir -p "$output"
# Numeric IDs, modes, links, SELinux labels and Linux file capabilities
# originate in the built ext4 images, not the build user's staging tree.
tar_options=(--format=pax --numeric-owner --xattrs --xattrs-include='*' --acls --selinux)
# Mount the partitions serially: Docker may expose only one available loop
# device at container creation even if the kernel can allocate more.
mount -t ext4 -o loop,ro,noload "$product/system.img" "$mtr/system"
tar "${tar_options[@]}" --exclude='./vendor' -C "$mtr/system" -cf "$output/native-rootfs.tar" .
umount "$mtr/system"
mount -t ext4 -o loop,ro,noload "$product/vendor.img" "$mtr/vendor"
tar "${tar_options[@]}" -C "$mtr" -rf "$output/native-rootfs.tar" vendor
umount "$mtr/vendor"
python3 "$script_dir/trim-browser-rootfs.py" "$output/native-rootfs.tar" "$output/browser-rootfs.tar"
# The trimmer publishes a private tempfile. Make the exported artifact
# readable by the non-root transfer user; guest metadata lives inside tar.
chmod 0644 "$output/browser-rootfs.tar"
python3 "$script_dir/verify-stage2-rootfs.py" "$output/native-rootfs.tar" "$output/browser-rootfs.tar" "${@:3}" > "$output/rootfs-verification.json"
# The raw partitions are retained independently alongside the tar exports.
cp --sparse=always "$product/system.img" "$product/vendor.img" "$output/"
(cd "$output"; sha256sum system.img vendor.img native-rootfs.tar browser-rootfs.tar rootfs-verification.json > sha256.txt; sha256sum -c sha256.txt)
