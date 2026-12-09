# Podish control-plane diagnostic (standalone Go WebAssembly)

**NON-SHIPPING QUALIFICATION PROBE — reference/oracle only.**

This is an explicitly invoked, loopback-only browser probe. It reuses the
pinned official Tailscale controlbase/TS2021 libraries for Noise IK and the
encrypted connection, plus HTTP/2 over that connection. It is not part of
the CoreCLR Browser publish or any guest startup/route/packet-forwarding
path. It never contacts the Tailscale SaaS control plane.

Build with the installed Go 1.25.6 via
`tests/tailnet/build-control-probe.sh`, and use
`tests/tailnet/chrome-control-probe.py` against the isolated local fixture.

The probe creates new machine, node and discovery keys in the WASM runtime
for each test identity, submits the authorized fixture credential over Noise,
reads the initial full netmap frame, refreshes the first node after the second
registers, and checks error/interactive-authorization responses. Only public
keys, selected public netmap fields, status and redacted errors are reported.
Private identities are not persisted or exported. It does not process map
deltas, follow authentication URLs, apply DNS/AllowedIPs/routes, forward
packets or expose any tunnel interface.
