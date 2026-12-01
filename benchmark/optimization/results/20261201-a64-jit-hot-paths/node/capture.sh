#!/bin/sh
set -eu

if [ "$#" -ne 7 ]; then
    echo "usage: $0 control|counts|dump|dump-host cold|workers OUTPUT PREVIOUS_PROFILE WORKSPACE RUNTIME CLI_DLL" >&2
    exit 2
fi

mode=$1
job=$2
output=$3
previous=$4
workspace=$5
runtime=$6
cli=$7
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)

verify_sha() {
    hash=$1
    file=$2
    printf '%s  %s\n' "$hash" "$file" | shasum -a 256 -c -
}

case $job in
    cold)
        workload=phase
        root=$workspace/panel-root
        modules=$root/opt/bench/webpack/node_modules
        verify_sha 50e0d6f7ebd0637769715433d10bde9d02034971bc985ef2cdab889bd9cdc99f "$root/opt/bench/node"
        verify_sha 97443b04badc906cc9732e350e99a0988614f9ccb1b60ea88259e44112ad8f35 "$root/opt/nested-training/minify.cjs"
        verify_sha eb469e206280321a3878f2335ec98aa2104a155079d8ed83a23029098dccd215 "$modules/fast-deep-equal/index.js"
        verify_sha f116f65dccf5ced7e36011b92caedc54b0c905294dd8e9b73aca1c8bb8f11a21 "$modules/terser/dist/bundle.min.js"
        verify_sha 093489aed324313395efcad2fa2aa667e2cece3415af94019254164e9d88b24c "$previous/minify-phases.cjs"
        ;;
    workers)
        workload=workers
        store=$runtime/store
        node_image="$store/.fiberpod/images/arm64@docker.io_library_node_16-bullseye-slim"
        verify_sha d09c34f17626ab66c8906508a831ea91dab4e5982b20c4d7a567ceaed42121bb "$node_image/usr/local/bin/node"
        verify_sha 1261925aa415c5d06f0ae386556a811fb610abef3172eebec7895fe75876f51f "$store/podish-native-gap-input/shared-node.js"
        ;;
    *)
        echo "unknown workload $job" >&2
        exit 2
        ;;
esac

case $mode in
    control|counts|dump) capture=wall ;;
    dump-host) capture=host ;;
    *)
        echo "unknown capture mode $mode" >&2
        exit 2
        ;;
esac

mkdir "$output"
output=$(CDPATH= cd -- "$output" && pwd)
vm_root=$(cat "$workspace/vm.path")
shasum -a 256 "$cli" "$(dirname "$cli")/Fiberish.Core.dll" "$(dirname "$cli")/libfibercpu.dylib" > "$output/package.sha256"

set -- podish "$workload" "$capture" "$output/run" --workspace "$workspace" --runtime "$runtime" --vm-root "$vm_root" --cli "$cli"
if [ "$capture" = host ]; then
    set -- "$@" --sample-delay 0.25 --sample-seconds 6 --map-delay 0.25
fi
if [ "$mode" != control ]; then
    python3 "$here/reduce.py" "$job" --ranges > "$output/ranges.txt"
    set -- "$@" --env FIBERCPU_ARM_PATH_RANGES "$output/ranges.txt"
    if [ "$mode" = counts ]; then
        set -- "$@" --env FIBERCPU_ARM_PATH_COUNTS "$output/counts.csv"
    else
        mkdir "$output/dump"
        set -- "$@" --env FIBERCPU_ARM_PATH_DUMP "$output/dump"
    fi
fi
python3 "$previous/profile.py" "$@"

if [ "$job" = workers ]; then
    log=$output/run/run.log
    tr -d '\r' < "$log" | grep -E '^smp-node version=v16\.20\.2 arch=arm64$|^smp-work-start pid=[0-9]+ workers=4$|^smp-work-end rounds=256$|^smp-node-check=|completed optimizing.*smpHot.*TURBOFAN' > "$output/acceptance.txt"
    grep -q '^smp-node version=v16\.20\.2 arch=arm64$' "$output/acceptance.txt"
    grep -q '^smp-work-end rounds=256$' "$output/acceptance.txt"
    grep -q '^smp-work-start pid=[0-9][0-9]* workers=4$' "$output/acceptance.txt"
    grep -q 'completed optimizing.*smpHot.*TURBOFAN' "$output/acceptance.txt"
fi

if [ "$mode" = counts ]; then
    python3 "$here/reduce.py" "$job" --counts "$output/counts.csv" > "$output/counts.json"
fi
