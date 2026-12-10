#!/bin/sh
# Keep the official local userspace exit daemon running in this terminal.
set -eu
umask 077
ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/../../.." && pwd)
TAILNET="${PODISH_TAILNET_DIR:-${PODISH_ARTIFACTS:-$ROOT/artifacts}/tailnet}"
D="$TAILNET/official-peer"
[ -x "$D/tailscaled-exit" ] || "$ROOT/tests/tailnet/official-exit/build.sh"
mkdir -p "$D/exit-daemon-state"
if [ -f "$D/exit-daemon.pid" ] && kill -0 "$(cat "$D/exit-daemon.pid")" 2>/dev/null; then
    echo "Exit fixture PID is already active; refusing a second daemon." >&2; exit 1
fi
PODISH_FIXTURE_CERT="$TAILNET/cert.pem" GODEBUG=x509usefallbackroots=1 \
TS_NO_LOGS_NO_SUPPORT=true TS_DEBUG_NETSTACK=true \
"$D/tailscaled-exit" --tun=userspace-networking --state="$D/exit-daemon-state/tailscaled.state" \
    --socket="$D/exit-daemon.sock" --no-logs-no-support --port=0 --verbose=2 > "$D/exit-daemon.log" 2>&1 &
pid=$!
echo "$pid" > "$D/exit-daemon.pid"
trap 'kill "$pid" 2>/dev/null || true' EXIT
n=0
until [ -S "$D/exit-daemon.sock" ]; do
    n=$((n+1))
    if [ "$n" -ge 20 ] || ! kill -0 "$pid" 2>/dev/null; then
        echo "Exit daemon did not become ready; see $D/exit-daemon.log" >&2; exit 1
    fi
    sleep 1
done
"$D/tailscale" --socket="$D/exit-daemon.sock" up --login-server=https://127.0.0.1:18443 \
    --auth-key=file:"$TAILNET/preauth-key" --hostname=podish-official-exit \
    --accept-dns=false --accept-routes=false --advertise-exit-node --timeout=30s
"$D/tailscale" --socket="$D/exit-daemon.sock" status --json > "$D/exit-status.json"
python3 - "$D/exit-status.json" <<'PY'
import json,sys
s=json.load(open(sys.argv[1]))
print("OFFICIAL_EXIT_READY IPs="+str(s["TailscaleIPs"])+" publicKey="+s["Self"]["PublicKey"])
PY
echo "Approve both advertised /0 routes for podish-official-exit in the isolated Headscale."
wait "$pid"
