#!/usr/bin/env bash
set -euo pipefail
D=$(cd "$(dirname "$0")" && pwd)
if [[ $# -ne 3 ]]; then
    echo "Usage: bash $0 INTEGRATION_DIR VM_NAME VM_ROOT" >&2
    exit 2
fi
I=$(cd "$1" && pwd)
vm=$2
vm_root=$3
export PATH="/opt/homebrew/opt/llvm@21/bin:/opt/homebrew/bin:$HOME/.orbstack/bin:$PATH"
mkdir -p "$D/captures/static"
cc1=/usr/local/libexec/gcc/aarch64-linux-gnu/13.5.0/cc1
orb -m "$vm" sudo -n chroot "$vm_root/gcc" sha256sum "$cc1" /benchmark/deflate.i </dev/null \
    > "$D/captures/static/fixture-sha.txt"
while read -r start end _; do
    [[ "$start" =~ ^0x ]] || continue
    orb -m "$vm" sudo -n chroot "$vm_root/gcc" /usr/bin/objdump -d \
        --start-address="$start" --stop-address="$end" "$cc1" </dev/null \
        > "$D/captures/static/guest-$start.txt"
done < "$D/cc1-ranges.txt"
nm -an "$D/cli/libfibercpu.dylib" > "$D/captures/static/probe-nm.txt"
nm -an "$I/candidate-cli/libfibercpu.dylib" \
    > "$D/captures/static/baseline-nm.txt"
