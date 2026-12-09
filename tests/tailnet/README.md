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
