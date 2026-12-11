#!/usr/bin/env bash
# Gate 2: exercise the real Android 13 loader and selected KosmicKrisp ICD.
set -euo pipefail
if [[ $# != 5 ]]; then
    echo "Usage: $0 CLI_DLL SMP_CLI_DLL ANDROID13_ROOTFS KOSMICKRISP_LIBRARY VULKAN_HEADERS_INCLUDE_DIR" >&2
    exit 2
fi
cli=$1 smp=$2 android=$3 driver=$4 headers=$5
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
logs=${PODISH_VK_ACCEPTANCE_LOG_DIR:-"$repo/.tmp/passthrough-acceptance"}
mkdir -p "$logs/tmp"
export TMPDIR="$logs/tmp"
run_case() {
    local name=$1 build=$2
    shift 2
    local host="$logs/$name.host.log" guest="$logs/$name.guest.log"
    rm -f "$host" "$guest"
    env PODISH_VK_PASSTHROUGH_WORKLOAD=1 PODISH_VK_PASSTHROUGH_LOG="$host" \
        PODISH_VK_SMP=0 PODISH_VULKAN_VALIDATION=0 PODISH_VK_ABNORMAL_EXIT=0 PODISH_VK_ABNORMAL_BLOCKED=0 \
        PODISH_KOSMICKRISP_API_CEILING=1.4 PODISH_VK_EXPECT_API_MINOR=4 PODISH_VK_ARENA_STRESS=0 \
        "$@" "$here/run-android-vulkan-loader.sh" "$build" "$android" "$driver" "$headers" |& tee "$guest"
    if grep -qE 'FAIL:|FAIL line|\[CRASH\]' "$guest"; then return 1; fi
    grep -q 'PASS: physical API' "$guest"
}
check_workload() {
    grep -q 'PASS: passthrough workload complete' "$logs/$1.guest.log"
    grep -q 'Vulkan shared host imports 8, direct guest mappings 8' "$logs/$1.host.log"
}
run_case full "$cli" PODISH_VK_ARENA_STRESS=1
check_workload full
grep -q '8300 dispatch wrappers crossed arena segment' "$logs/full.guest.log"
run_case ceiling "$cli" PODISH_KOSMICKRISP_API_CEILING=1.2 PODISH_VK_EXPECT_API_MINOR=2
check_workload ceiling
run_case smp "$smp" PODISH_VK_SMP=1
check_workload smp
grep -Eq 'Vulkan SMP native recording peak concurrency [2-9][0-9]*' "$logs/smp.host.log"
run_case validation "$smp" PODISH_VK_SMP=1 PODISH_VULKAN_VALIDATION=1
check_workload validation
grep -q 'validation True' "$logs/validation.host.log"
if grep -q 'Vulkan VVL ERROR' "$logs/validation.host.log"; then
    grep 'Vulkan VVL ERROR' "$logs/validation.host.log"
    exit 1
fi
echo "PASS: Host VVL 0 errors"
run_case abnormal "$cli" PODISH_VK_ABNORMAL_EXIT=1
grep -q 'exiting with submitted native work and live mappings' "$logs/abnormal.guest.log"
grep -q 'Vulkan session native work retired; remaining resources destroyed' "$logs/abnormal.host.log"
if grep -q 'quarantined' "$logs/abnormal.host.log"; then exit 1; fi
run_case blocked "$cli" PODISH_VK_ABNORMAL_BLOCKED=1
grep -q 'exiting with unresolved native timeline dependency' "$logs/blocked.guest.log"
grep -q 'Vulkan device quarantined: native work did not retire' "$logs/blocked.host.log"
echo "PASS: full passthrough acceptance (logs: $logs)"
