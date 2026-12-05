#!/usr/bin/env bash
# Runtime backend selection: a real KosmicKrisp ICD is accepted, and an
# optional other native ICD must be rejected before guest execution.
# The negative test does not introduce another driver dependency.
set -euo pipefail
if [[ $# != 4 && $# != 5 ]]; then
    echo "Usage: $0 CLI_DLL ANDROID13_ROOTFS KOSMICKRISP_LIBRARY VULKAN_HEADERS_INCLUDE [UNSUPPORTED_ICD]" >&2
    exit 2
fi
here="$(cd "$(dirname "$0")" && pwd)"
cli=$1 root=$2 driver=$3 headers=$4
"$here/run-direct-bridge.sh" "$cli" "$root" "$driver" "$headers"
log="$(mktemp)"
trap 'rm -f "$log"' EXIT
expect_rejection() {
    local library=$1 expected=$2
    if "$here/run-direct-bridge.sh" "$cli" "$root" "$library" "$headers" >"$log" 2>&1; then
        cat "$log" >&2
        echo "FAIL: unsupported driver was accepted: $library" >&2
        exit 1
    fi
    if ! grep -Fq "$expected" "$log"; then
        cat "$log" >&2
        echo "FAIL: driver selection did not report the expected rejection" >&2
        exit 1
    fi
}
expect_rejection relative-driver.dylib 'PODISH_KOSMICKRISP_LIBRARY must be an absolute host path'
if [[ $# == 5 ]]; then
    expect_rejection "$5" 'only KosmicKrisp is supported'
fi
echo "PASS: KosmicKrisp-only runtime selection"
