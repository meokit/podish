# Disposable Headscale control-plane fixture (macOS arm64)

`./start-headscale.sh` downloads Headscale 0.29.8 (pinned SHA-256), prepares
a local self-signed P-256 TLS certificate, starts Headscale with SQLite and its
embedded DERP, and creates an isolated user and short-lived reusable preauth
key. Everything is under `/tmp/podish-tailnet/` with mode 0700. The HTTP/TLS,
gRPC and STUN listeners bind to loopback only (18443, 18444 and 13478).
No system daemon, global trust store, routing or DNS configuration is changed.

```sh
tests/tailnet/start-headscale.sh
python3 tests/tailnet/probe-websocket.py
tests/tailnet/stop.sh
```

The Python probe trusts only the fixture certificate, verifies an HTTP 101
upgrade and the selected `tailscale-control-protocol` subprotocol and
Sec-WebSocket-Accept. It uses a synthetic invalid Noise initiation, so
an HTTP 101 is not proof of an authenticated control session.

The preauth key is in the private state directory, not stdout or the repo.
Start reuses it while fresh; use a new disposable fixture for an empty node
list. Stop checks the PID command and retains state/evidence. To clean up,
stop and remove this dedicated temporary directory explicitly (do not touch
the system Tailscale daemon).

## Full Chrome control-plane qualification

**Non-shipping qualification probe / oracle only:** the standalone module
`Podish.ControlProbe` does not participate in the product build. It is built with the installed Go
toolchain (1.25.6 tested, `GOTOOLCHAIN=local`). It does not alter the CoreCLR
product build. The test page uses process-local Chrome certificate-error
override solely for this self-signed fixture. The public Noise control key
is bootstrapped with a certificate-verified Python GET because the fixture
`/key` response does not provide cross-origin access headers. All Noise,
registration and map HTTP/2 exchanges run in Chrome's Go WASM runtime.

```sh
tests/tailnet/start-headscale.sh
tests/tailnet/build-control-probe.sh
python3 tests/tailnet/chrome-control-probe.py --out /tmp/podish-tailnet/chrome-new-run
tests/tailnet/stop.sh
```

Each probe creates two fresh identities (no persistent key storage or
OS Tailscale daemon), plus distinct failed/pending registration attempts.
Re-running against an existing SQLite database retains old registered
nodes; both newly created nodes must appear in each other's netmap.
Use a fresh fixture directory if exactly two nodes are required.

## Rust Native control codec qualification

The Rust ignored integration test exercises the same sans-I/O Noise/HTTP/2
codec linked into the Browser static library. It uses the isolated localhost
fixture only; native TLS and WebSocket dependencies are test-only.
Seed at least one registered peer using the Go oracle above before running.

The fixture certificate now explicitly declares serverAuth EKU and leaf
constraints. If a previously generated certificate lacks these, stop the
fixture and move its two TLS files into a private backup (keep the SQLite
and Noise keys); the next start will regenerate the certificate. Do not
install it into the system trust store.

```sh
tests/tailnet/start-headscale.sh
curl -fsS --cacert /tmp/podish-tailnet/cert.pem \
  'https://localhost:18443/key?v=131' > /tmp/podish-tailnet/control-key-public.json
cargo +stable test --locked --manifest-path Fiberish.Netstack/Cargo.toml \
  control_native_headscale -- --ignored --nocapture
tests/tailnet/stop.sh
```

The test reads the fixture credential privately, verifies the TLS leaf and
Noise server public key, and prints only authorization results and public
netmap fields. It creates a temporary identity on each run; it does not
persist node private keys or connect the guest/data plane.

## Rust control session in real Chrome (CoreCLR + Rust)

Use the normal, qualified shared-memory Podish.Browser publish, not the Go
probe artifact. The test requires an already registered fixture peer
(the Go oracle or Native control qualification above can seed it).

```sh
D=/tmp/podish-control-browser-new
tests/tailnet/start-headscale.sh
python3 Podish.Browser/scripts/shared_toolchain.py \
  --root /private/tmp/podish-formal-cache.0QIfey --jobs 4 publish --out "$D/publish"
python3 tests/tailnet/chrome-rust-control.py "$D/publish/wwwroot" --out "$D/chrome"
node --test tests/browser/control-sab.test.mjs
tests/tailnet/stop.sh
```

The certificate-checked public-key bootstrap is the only host-side control
request. Chrome performs the actual WebSocket, Noise, registration, and
map exchange. The CLI is used only to count registered nodes. The test
exports a newly generated identity explicitly into caller memory, reuses
it after an ordinary WS close and in an independent Chrome process, and
checks that the StableID and node count stay unchanged. It does not store
keys in browser localStorage, files, or logs. A separate Chrome process
without the certificate override must reject the self-signed TLS leaf.
Only that negative test is allowed a certificate-related console error.

The API is opt-in (`startControlSession`); the caller owns polling,
reconnection, explicit confidential identity storage, and stopping it.
The initial full map is a snapshot. Subsequent non-keepalive map updates
mark it stale rather than silently applying a partial delta. The Go
probe remains a non-shipping protocol oracle.
