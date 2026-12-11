# Strict live Tailnet qualification path

This is the next safety boundary after [interactive control login](browser-tailscale-login.md).
It is **still qualification-only**. It is an intentionally conservative IPv4
outbound TCP/UDP subset, not full Tailscale client compatibility or a
qualification result for a live user's tailnet.

## Routing and policy contract

The UI's explicit `startLiveTailnetRelay(control, region, exitNodeKey)`
takes the same control session used for authorization. There is no credential
or policy injection from JS. Rust uses the authenticated initial MapResponse
and its packet filter to create the strict relay. The old snapshot-only
`startTailnetRelay` is retained solely for existing qualification fixtures;
the product UI must not use it. Both remain forbidden in Release via
`PODISH_QUALIFICATION` and the publish export scan.

- `PacketFilter` and initial named `PacketFilters` are combined according
  to the pinned tailcfg semantics (base replacement, named deletion, reset).
  Missing, empty, non-applicable, malformed, unrecognized or unsupported
  policy cannot grant forwarding.
- Rules support validated IPv4 host, CIDR and wildcard terms; recognized
  IPv6 terms cannot match the IPv4-only transport. TCP/UDP destination port
  ranges are checked against the node's authenticated IPv4 source address.
  Deprecated bit masks, ranges, source capabilities, CapGrant and unknown
  protocols are not interpreted as allow-all. ICMP is not supported here.
- Peer visibility and AllowedIPs do not establish packet permission.
  The strict map keeps only machine-authorized, non-unsupported peers,
  their explicitly allowed own IPv4 /32 routes, and explicitly selected
  approved online public IPv4 exit candidates. No subnet routing or implicit
  exit selection. The packet filter is checked independently of the route.
- Outgoing TCP flows start with SYN; UDP and TCP use exact bounded reply
  tuples keyed by the authenticated peer and protocol. Unsolicited inbound
  connections are disallowed, including direct tailnet connections. A
  received packet must match the authenticated peer, source route, local
  destination, permitted outbound policy and existing reply tuple.
- The resolver can use a limited explicit DNS configuration. Strict mode
  does not add the old hard-coded public resolver fallback. Split DNS,
  extra records, filtered domains, unsupported resolver transports and
  conflicting DNS policies prevent strict preparation instead of silently
  relaxing the policy.

The upstream Tailscale packet filter is designed around receiver-side
enforcement. An outbound-only client that additionally requires an
explicit matching rule may reject users whose current control map does
not contain a sufficient outbound rule. This is a deliberate safe failure,
not an implementation of all Tailscale grants/ACL semantics.

Other unsupported policy/route conditions include finite key expiry (the
strict path does not yet evaluate control-clock expiry), Tailnet Lock,
per-node/domain data-plane audit logging, address masquerading for a peer,
unsigned PeerAPI-only peers, WireGuard-only peers, and subnet routes.
No implemented path attempts to use these restrictions as a permission.

## Live control and revocation

- `PrepareLiveTailnetDataPlane` retains the same Rust control handle.
  Before relay preflight or forwarding, the owner worker drains the bounded
  control input and checks its authorized policy state. Guest code cannot
  supply a different map. Page-side control polling is suspended once the
  relay owns the stream.
- A valid map lease is refreshed only by an authenticated pure keepalive.
  The limit is 120 elapsed seconds between complete control map frames.
  Input that is part of an incomplete Noise/H2/map frame pauses forwarding
  until the frame is understood.
- **Any** non-pure-keepalive update invalidates the snapshot. This includes
  peer deletion, key or route changes and packet-filter updates. It also
  includes ambiguous/unknown changes; the code does not pretend to merge
  an unsupported delta. A fresh login/reconnect and explicit selection are
  required. This is an intentionally availability-limiting first step,
  not general delta application.
- Disconnect, protocol errors, no fresh lease, control I/O failure and
  invalidation permanently close the strict relay. No packet gets copied
  out by the Rust step after the invalidity has been observed.
- Revocation clears queued DERP/IP packets, per-peer WireGuard engines,
  reply tuples, and the namespace's DNS state and tunnel packet queues.
  The managed worker changes the DERP SAB status to closed and notifies
  the page to close its WebSocket. The guest is force-stopped rather than
  retaining established sockets with an obsolete route. There is no host
  socket fallback.

Packets already submitted to the browser's WebSocket or transmitted
before a control update arrives cannot be unsent. The page transport checks
the shared closed status before submitting additional output. Actual
concurrent-wake and in-flight buffer behavior still requires end-to-end
qualification; this is not a formal revocation-latency bound.

## Tests

Using a separate Cargo target directory, Rust 1.99.1:

- qualification: **54 passed, 0 failed**, 2 opt-in native probes ignored;
- default feature set: **51 passed, 0 failed**, 2 ignored.

New tests exercise decoded authenticated Noise/H2 initial and withdrawal
frames, partial keepalive frames, missing/unsupported policies, named filter
deletion/reset, no permission for an unauthorized peer/subnet route,
source/destination/protocol/port matching, reverse reply tuples, expiry and
disconnect, and the live relay FFI rejecting a revoked control handle and
returning zero payload. The destructive withdrawal simulation uses only
local fixture state and clears the DNS resolver and queued packets.

The combined Node login, Control SAB and DERP SAB tests have 13 passes;
the new SAB test checks pending output is not sent after shared status
closure. Two Python synthetic publish-scanner tests verify the new live
entry point causes Release rejection while the control-only followup does
not.

### Rebuilt Chromium integration (2026-12-11)

The coordinated qualification publish was rebuilt and shared-memory audit
passed 37/37. The new optional Playwright harness uses an isolated
Headscale server (local-only ports, its own DB, certificate and temporary
keys) and a local certificate pin in a fresh Chrome process. It never
touches the main qualification fixture or a real account.

```sh
python3 tests/tailnet/chrome-live-control.py \
  artifacts/andish-browser-qualification/wwwroot \
  --headscale /path/to/sha256-verified/headscale
```

Observed initial interactive login + retained live control + administered
peer withdrawal:

```json
{
  "peer": ["Connecting", "Registered", "Netmap"],
  "interactiveInitial": ["Connecting", "AuthNeeded"],
  "interactiveFollowup": ["Registered", "Netmap"],
  "live": {"ready": true, "livePolicy": true},
  "withdrawn": {"ready": false, "livePolicy": true, "peers": 0, "liveFlows": 0},
  "status": "PASS"
}
```

The same test with `--guest` compiles a small real AArch64 Linux
userspace program with Zig, packages an inline synthetic rootfs, and uses
`StartStoredImageShell`. The guest sends only to the registered local
fixture peer. The harness deliberately deletes that fixture peer after
observing the guest's READY and TICK markers while it is still running.
Observed:

```json
{
  "guestBeforeWithdrawal": {"ready": true, "exited": false},
  "guestRevocation": {
    "exited": true,
    "exitCode": 1,
    "revoked": true,
    "queuesEmpty": true,
    "handshakeAttempted": true,
    "subsequentRoute": false,
    "guestStoppedTicking": true
  },
  "status": "PASS"
}
```

Exit code 1 is the observed forced-stop path, not a clean guest
self-termination. `subsequentRoute` and `guestStoppedTicking` are
assertions over observed relay status and guest output after revocation,
not a packet capture of the network. The peer had no responding guest
data plane; this verifies a real WG handshake attempt and guest
termination, **not an established TCP/UDP data flow**. Earlier runs
also observed unsolicited control invalidation before or shortly after
guest startup (with no deliberate withdrawal). These stopped the guest
instead of forwarding on a stale policy. The conservative invalidation
of ordinary updates is a demonstrated availability limitation, not an
end-to-end delta implementation.

No actual external tailnet policy has been granted or modified. The
official transport probe in the login document stopped before enrollment.
Real official account authorization, a sustained supported guest TCP/DNS
data flow, safe handling of ordinary harmless netmap updates, and
concurrent packet revocation latency remain release gates. Public release
is not enabled by this work.
