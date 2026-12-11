#!/bin/sh
set -eu
umask 077
ROOT="$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)"
D="${PODISH_TAILNET_DIR:-${PODISH_ARTIFACTS:-$ROOT/artifacts}/tailnet}/control-probe"
mkdir -p "$D"
# Respect the already-installed host Go toolchain; never auto-download an SDK.
export GOTOOLCHAIN=local GOOS=js GOARCH=wasm
cd "$ROOT/Podish.ControlProbe"
go version
go build -mod=readonly -trimpath -ldflags="-s -w" -o "$D/control-probe.wasm" .
cp "$(go env GOROOT)/lib/wasm/wasm_exec.js" "$D/wasm_exec.js"
wc -c "$D/control-probe.wasm"
