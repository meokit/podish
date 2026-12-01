#!/bin/sh
# Run fresh default-region CLI invocations with an alternating A/B order.
set -eu

workspace=$1
runtime=$2
reference=$3
candidate=$4
output=$5
pairs=${6:-3}
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
vm_root=$(cat "$workspace/vm.path")
mkdir -p "$output"

run() {
    workload=$1
    arm=$2
    trial=$3
    case "$arm" in
        base) cli=$reference ;;
        baked) cli=$candidate ;;
    esac
    repeats=1
    if [ "$workload" = cold ]; then repeats=2; fi
    python3 "$here/profile.py" podish "$workload" wall "$output/$workload-$trial-$arm" \
        --workspace "$workspace" --runtime "$runtime" --vm-root "$vm_root" \
        --cli "$cli" --repeats "$repeats"
}

for job in ${PODISH_NODE_AB_WORKLOADS:-workers async cold}; do
    trial=0
    while [ "$trial" -le "$pairs" ]; do
        if [ $((trial % 2)) -eq 0 ]; then order='base baked'; else order='baked base'; fi
        for arm in $order; do run "$job" "$arm" "$trial"; done
        trial=$((trial + 1))
    done
done
