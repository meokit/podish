#!/usr/bin/env bash
# Export matching Android ext4 images without extracting them on the host FS.
# Run as root on Linux with loop mounts available (e.g. a privileged builder).
set -euo pipefail
if [[ $# != 2 ]]; then
    echo "Usage: $0 <built-product-directory> <new-artifact-directory>" >&2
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
for part in system vendor; do
    mount -t ext4 -o loop,ro,noload "$product/$part.img" "$mtr/$part"
done
# Numeric IDs, modes, links, SELinux labels and Linux file capabilities
# originate in the built ext4 images, not the build user's staging tree.
tar_options=(--format=pax --numeric-owner --xattrs --xattrs-include='*' --acls --selinux)
tar "${tar_options[@]}" --exclude='./vendor' -C "$mtr/system" -cf "$output/native-rootfs.tar" .
tar "${tar_options[@]}" -C "$mtr" -rf "$output/native-rootfs.tar" vendor
python3 "$script_dir/trim-browser-rootfs.py" "$output/native-rootfs.tar" "$output/browser-rootfs.tar"
python3 "$script_dir/verify-stage2-rootfs.py" "$output/native-rootfs.tar" "$output/browser-rootfs.tar" > "$output/rootfs-verification.json"
# The raw partitions are retained independently alongside the tar exports.
cp --sparse=always "$product/system.img" "$product/vendor.img" "$output/"
(cd "$output"; sha256sum system.img vendor.img native-rootfs.tar browser-rootfs.tar rootfs-verification.json > sha256.txt; sha256sum -c sha256.txt)
