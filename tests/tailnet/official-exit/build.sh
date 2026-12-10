#!/bin/sh
# Build official pinned tailscaled in an isolated test configuration.
set -eu
umask 077
ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/../../.." && pwd)
TAILNET="${PODISH_TAILNET_DIR:-${PODISH_ARTIFACTS:-$ROOT/artifacts}/tailnet}"
D="$TAILNET/official-peer"
mkdir -p "$D"
cd "$ROOT/tests/tailnet/official-echo"
export GOTOOLCHAIN=local
go mod download tailscale.com
M=$(go list -m -f '{{.Dir}}' tailscale.com)
# Go forbids overlays in the module cache. Copy the pinned module, adding
# only the fixture trust init; do not edit the cache or the forwarding code.
SRC=$(mktemp -d "$D/official-source.XXXXXX")
cp -R "$M/." "$SRC/"
chmod u+w "$SRC/cmd/tailscaled"
cp "$ROOT/tests/tailnet/official-exit/fixture-root.go" "$SRC/cmd/tailscaled/podish_fixture_root.go"
cd "$SRC"
go build -mod=readonly -o "$D/tailscaled-exit" ./cmd/tailscaled
go build -mod=readonly -o "$D/tailscale" ./cmd/tailscale
printf 'Official source copy: %s\n' "$SRC"
PODISH_FIXTURE_CERT="$TAILNET/cert.pem" GODEBUG=x509usefallbackroots=1 "$D/tailscaled-exit" --version
