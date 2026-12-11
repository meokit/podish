#!/bin/sh
set -eu
ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
D="${PODISH_TAILNET_DIR:-${PODISH_ARTIFACTS:-$ROOT/artifacts}/tailnet}"
[ -f "$D/headscale.pid" ] || exit 0
pid="$(cat "$D/headscale.pid")"
if kill -0 "$pid" 2>/dev/null; then
  case "$(ps -p "$pid" -o command=)" in
    "$D/headscale --config $D/config.yaml serve") kill "$pid" ;;
    *) echo "PID file does not identify our fixture; refusing to kill it." >&2; exit 1 ;;
  esac
  n=0
  while kill -0 "$pid" 2>/dev/null; do
    n=$((n+1)); [ "$n" -lt 30 ] || { echo "Fixture did not stop." >&2; exit 1; }
    sleep 1
  done
fi
rm -f "$D/headscale.pid"
echo "Stopped local headscale; state retained in $D."
