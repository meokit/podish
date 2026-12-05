#!/usr/bin/env bash
# Host Zink selection exercises the real driver identity before guest startup.
# An optional installed non-KosmicKrisp ICD is used only for negative testing.
set -euo pipefail
if [[ $# != 4 && $# != 5 ]]; then
    echo "Usage: $0 CLI_DLL I386_GLIBC_ROOTFS ZINK_FRAMEWORK KOSMICKRISP_LIBRARY [UNSUPPORTED_ICD]" >&2
    exit 2
fi
cli=$1; root=$2; zink=$3; driver=$4
here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
glue=${PODISH_GLES_GUEST_DIR:-"$tmp/glue"}
if [[ ! -f "$glue/libEGL.so.1" ]]; then
    "$repo/graphics/build-generated-glue.sh" "$glue"
fi
"${ZIG:-zig}" cc -target x86-linux-gnu.2.11 -O2 -Wall -Wextra -Werror \
    -I"$repo/graphics/guest/include" "$here/direct-host.c" \
    -L"$glue" -lEGL -lGLESv2 -ldl -o "$root/podish-direct-host-probe"
export PODISH_HOST_GL_BACKEND=zink PODISH_HOST_ZINK_LIBRARY="$zink" PODISH_GLES_GUEST_DIR="$glue"
# Setting a Host Zink driver is not the guest Vulkan opt-in.
unset PODISH_KOSMICKRISP_LIBRARY
run=("${DOTNET:-dotnet}" "$cli" run --rm --gles --rootfs "$root"
     -e PODISH_EXPECT_RENDERER=zink -e PODISH_EXPECT_PBUFFER_ONLY=1 -e PODISH_EXPECT_ES2_ONLY=1
     -- /podish-direct-host-probe)
PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY="$driver" "${run[@]}"
expect_rejection() {
    local selected=$1 expected=$2
    if PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY="$selected" "${run[@]}" >"$tmp/reject" 2>&1; then
        cat "$tmp/reject" >&2
        echo "FAIL: Host Zink accepted unsupported configuration" >&2
        exit 1
    fi
    if ! grep -Fq "$expected" "$tmp/reject"; then
        cat "$tmp/reject" >&2
        echo "FAIL: unexpected Host Zink rejection" >&2
        exit 1
    fi
}
expect_rejection relative-driver.dylib 'must be absolute host paths'
expect_rejection '' 'PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY'
if [[ $# == 5 ]]; then
    expect_rejection "$5" 'only KosmicKrisp is supported'
fi
echo 'PASS: KosmicKrisp-only native Zink driver selection'
