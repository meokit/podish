#!/usr/bin/env bash
set -euo pipefail
D=$(cd "$(dirname "$0")" && pwd)
if [[ $# -ne 2 ]]; then
    echo "Usage: bash $0 RUNTIME_DIR VM_NAME" >&2
    exit 2
fi
R=$(cd "$1" && pwd)
export PATH="/opt/homebrew/opt/llvm@21/bin:/opt/homebrew/bin:$R/sdk11:$HOME/.orbstack/bin:$PATH"
export PODISH_SKIP_BLOCKS_EXPORT=1 DOTNET_TieredCompilation=0 LC_ALL=C
mkdir -p "$D/calibration-root" "$D/calibration-out"
clang -target aarch64-linux-gnu -c "$D/calibration.S" -o "$D/calibration-out/guest.o"
ld.lld --static -Ttext=0x2400000 --entry=_start "$D/calibration-out/guest.o" -o "$D/calibration-root/calibration"
llvm-nm -n "$D/calibration-root/calibration" > "$D/calibration-out/guest.symbols"
llvm-objdump -d "$D/calibration-root/calibration" > "$D/calibration-out/guest-disassembly.txt"
awk '/cal_first/{printf "0x%s ",$1} /cal_last/{printf "0x%s\n",$1}' "$D/calibration-out/guest.symbols" \
    > "$D/calibration-out/ranges"
orb -m "$2" "/mnt/mac$D/calibration-root/calibration" </dev/null
cd "$R/store"
for mode in off exact region; do
    FIBERCPU_ARM_PATH_RANGES="$D/calibration-out/ranges" FIBERCPU_ARM_PATH_COUNTS="$D/calibration-out/$mode.csv" \
        dotnet "$D/cli/Podish.Cli.dll" run --rm --log-driver none --vcpus 1 --rootfs "$D/calibration-root" \
        "-XX:JitMode=$mode" -XX:JitHotThreshold=8 -XX:JitWorkers=0 -- /calibration \
        > "$D/calibration-out/$mode.log" 2>&1
done
python3 "$D/check-calibration.py" "$D/calibration-out"
