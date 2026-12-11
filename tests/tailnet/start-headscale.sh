#!/bin/sh
# Disposable, local-only fixture. Never touches the system Tailscale daemon.
set -eu
umask 077
ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
# Never /tmp: a reboot or macOS pruning wipes the pinned database and keys.
D="${PODISH_TAILNET_DIR:-${PODISH_ARTIFACTS:-$ROOT/artifacts}/tailnet}"
VERSION=0.29.8
SHA=7348ad39eabc943dad14b78d268bd43c2189aae34756ee60e5f09ce36b54c4d3
mkdir -p "$D"
chmod 700 "$D"
if [ "$(uname -s)-$(uname -m)" != Darwin-arm64 ]; then
  echo "This pinned headscale fixture is for macOS arm64." >&2; exit 1
fi
if [ ! -f "$D/headscale" ]; then
  curl -fL --retry 1 "https://github.com/juanfont/headscale/releases/download/v$VERSION/headscale_${VERSION}_darwin_arm64" -o "$D/headscale.download"
  printf '%s  %s\n' "$SHA" "$D/headscale.download" | shasum -a 256 -c
  mv "$D/headscale.download" "$D/headscale"
  chmod 700 "$D/headscale"
fi
printf '%s  %s\n' "$SHA" "$D/headscale" | shasum -a 256 -c
if [ ! -f "$D/cert.pem" ] || [ ! -f "$D/tls.key" ]; then
  openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -days 7 \
    -subj /CN=localhost -addext "subjectAltName=DNS:localhost,IP:127.0.0.1" \
    -addext "basicConstraints=critical,CA:FALSE" -addext "keyUsage=critical,digitalSignature" \
    -addext "extendedKeyUsage=serverAuth" \
    -keyout "$D/tls.key" -out "$D/cert.pem" >"$D/cert-create.log" 2>&1
fi
cat > "$D/config.yaml" <<CONFIG
server_url: https://localhost:18443
listen_addr: 127.0.0.1:18443
metrics_listen_addr: ""
grpc_listen_addr: 127.0.0.1:18444
grpc_allow_insecure: false
noise:
  private_key_path: $D/noise.key
prefixes:
  v4: 100.64.0.0/10
  v6: fd7a:115c:a1e0::/48
  allocation: sequential
derp:
  server:
    enabled: true
    region_id: 999
    region_code: podish-local
    region_name: Podish local fixture
    verify_clients: true
    stun_listen_addr: "127.0.0.1:13478"
    private_key_path: $D/derp.key
    automatically_add_embedded_derp_region: true
    ipv4: 127.0.0.1
  urls: []
  paths: []
  auto_update_enabled: false
disable_check_updates: true
database:
  type: sqlite
  sqlite:
    path: $D/headscale.sqlite
    write_ahead_log: true
tls_cert_path: $D/cert.pem
tls_key_path: $D/tls.key
log:
  level: info
  format: text
policy:
  mode: file
  path: ""
dns:
  # MagicDNS is part of this fixture: the client resolves peers from the netmap
  # locally, and public names are forwarded to the listed resolver through the exit.
  magic_dns: true
  base_domain: podish.test
  override_local_dns: true
  nameservers:
    global:
      - 8.8.8.8
unix_socket: $D/headscale.sock
unix_socket_permission: "0600"
logtail:
  enabled: false
CONFIG
"$D/headscale" --config "$D/config.yaml" configtest > "$D/configtest.log" 2>&1
if [ -f "$D/headscale.pid" ] && kill -0 "$(cat "$D/headscale.pid")" 2>/dev/null; then
  pid="$(cat "$D/headscale.pid")"
  case "$(ps -p "$pid" -o command=)" in
    "$D/headscale --config $D/config.yaml serve") ;;
    *) echo "PID file does not identify our fixture; refusing to touch it." >&2; exit 1 ;;
  esac
else
  nohup "$D/headscale" --config "$D/config.yaml" serve >>"$D/headscale.log" 2>&1 </dev/null &
  echo "$!" > "$D/headscale.pid"
fi
n=0
until curl -fsS --cacert "$D/cert.pem" https://localhost:18443/health >/dev/null 2>&1; do
  n=$((n+1))
  if [ "$n" -ge 30 ] || ! kill -0 "$(cat "$D/headscale.pid")" 2>/dev/null; then
    echo "Headscale did not become ready; see $D/headscale.log" >&2; exit 1
  fi
  sleep 1
done
# Query only the user metadata, not the auth key. Key output never goes to stdout.
"$D/headscale" --config "$D/config.yaml" users list -o json >"$D/users.json"
id="$(python3 -c 'import json,sys; data=json.load(open(sys.argv[1])); print(next((u["id"] for u in (data or []) if u["name"]=="podish-probe"),""))' "$D/users.json")"
if [ -z "$id" ]; then
  "$D/headscale" --config "$D/config.yaml" users create podish-probe -o json > "$D/user.json"
  id="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["id"])' "$D/user.json")"
fi
# Reusable only inside this temporary isolated fixture, so two browser nodes
# can register. Do not print or commit this credential.
if [ ! -s "$D/preauth-key" ] || ! python3 -c 'import os,sys,time; sys.exit(not (time.time()-os.stat(sys.argv[1]).st_mtime < 3000))' "$D/preauth-key"; then
  "$D/headscale" --config "$D/config.yaml" preauthkeys create --user "$id" --reusable --expiration 1h > "$D/preauth-key.tmp"
  chmod 600 "$D/preauth-key.tmp"
  mv "$D/preauth-key.tmp" "$D/preauth-key"
fi
"$D/headscale" version
echo "Ready: https://localhost:18443 (preauth credential stored privately in $D/preauth-key)"
