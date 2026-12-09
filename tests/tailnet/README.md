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

The standalone module `Podish.ControlProbe` is built with the installed Go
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
