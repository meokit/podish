#!/usr/bin/env bash
set -euo pipefail
D=$(cd "$(dirname "$0")" && pwd)
B=/private/tmp/podish-arm64-native-gap.9qkwpxuT
export PATH="/opt/homebrew/opt/llvm@21/bin:/opt/homebrew/bin:$HOME/.orbstack/bin:$PATH"
mkdir -p "$D/captures/static"
vm=$(cat "$B/vm.path")
cc1=/usr/local/libexec/gcc/aarch64-linux-gnu/13.5.0/cc1
orb -m fibercpu-coremark sudo -n chroot "$vm/gcc" sha256sum "$cc1" /benchmark/deflate.i </dev/null \
    > "$D/captures/static/fixture-sha.txt"
while read -r start end _; do
    [[ "$start" =~ ^0x ]] || continue
    orb -m fibercpu-coremark sudo -n chroot "$vm/gcc" /usr/bin/objdump -d \
        --start-address="$start" --stop-address="$end" "$cc1" </dev/null \
        > "$D/captures/static/guest-$start.txt"
done < "$D/cc1-ranges.txt"
nm -an "$D/cli/libfibercpu.dylib" > "$D/captures/static/probe-nm.txt"
nm -an /private/tmp/a64-perl-profile.MLsNLIxO/integration/candidate-cli/libfibercpu.dylib \
    > "$D/captures/static/baseline-nm.txt"
