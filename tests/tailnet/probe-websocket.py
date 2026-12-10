#!/usr/bin/env python3
"""Probe only the local fixture's HTTP WebSocket upgrade; no Noise login."""
import base64
import hashlib
import http.client
import os
import ssl
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from fixture_state import STATE  # noqa: E402
ctx = ssl.create_default_context(cafile=str(STATE / "cert.pem"))
key = base64.b64encode(os.urandom(16)).decode()
expected = base64.b64encode(hashlib.sha1(
    (key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest()).decode()
conn = http.client.HTTPSConnection("localhost", 18443, context=ctx, timeout=5)
try:
    conn.request("GET", "/ts2021?X-Tailscale-Handshake=AAAA", headers={
        "Connection": "Upgrade", "Upgrade": "websocket",
        "Sec-WebSocket-Version": "13", "Sec-WebSocket-Key": key,
        "Sec-WebSocket-Protocol": "tailscale-control-protocol",
        "Origin": "https://localhost:18443",
    })
    r = conn.getresponse()
    print(f"HTTP/{r.version // 10}.{r.version % 10} {r.status} {r.reason}")
    for name, value in r.getheaders():
        print(f"{name}: {value}")
    if r.status != 101:
        print("body:", repr(r.read(65536).decode(errors="replace")))
        raise SystemExit(1)
    assert r.getheader("Sec-WebSocket-Protocol") == "tailscale-control-protocol"
    assert r.getheader("Sec-WebSocket-Accept") == expected
    print("PASS WebSocket upgrade; synthetic invalid Noise initiation is not a session.")
finally:
    conn.close()
