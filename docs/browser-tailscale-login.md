# Browser Tailscale interactive login

The low-level control client in [browser-tailscale-derp-design.md](browser-tailscale-derp-design.md)
§12 used a local Headscale preauth key and treated `AuthNeeded` as terminal.
The control-plane adapter now supports interactive authorization, without
collecting the user's Tailscale password or accepting a shared product auth key.
This is not a qualification of the public guest data plane.

## Official coordination transport

The pinned upstream protocol reference remains `tailscale.com@v1.92.5`:

- `tailcfg.RegisterRequest.Followup` and
  `control/controlclient/direct.go` describe the second registration request
  on the **same machine/node identity** after the server returns an `AuthURL`.
  The request can wait on the user completing authorization.
- `control/controlhttp/controlhttpserver/acceptWebsocket` accepts the
  `tailscale-control-protocol` WebSocket subprotocol and a base64
  `X-Tailscale-Handshake` query parameter.
- `control/ts2021.AddLBHeader` adds the public node key to the `Ts-Lb`
  header on registration/map requests.

Observed from the development host on 2026-12-11:

1. A TLS-verified request to `https://controlplane.tailscale.com/key?v=131`
   with `Origin: https://andish.meokit.com` returned HTTP 200,
   `Access-Control-Allow-Origin: *`.
2. The opt-in Native transport preflight, with the same Origin header,
   returned HTTP 101, accepted the control subprotocol and completed the
   existing Rust Noise IK handshake and HTTP/2 SETTINGS exchange in 1.18 s.
   It closed **before /machine/register**. This did not enroll a device,
   use an account, or perform any real registration/map request.

Reproduce the public transport-only preflight (no account or credentials):

```sh
export TS_OFFICIAL_CONTROL_PUBLIC="$(curl -fsS --max-time 15 \
    'https://controlplane.tailscale.com/key?v=131' |
    python3 -c 'import json,sys; print(json.load(sys.stdin)["publicKey"])')"
cargo +1.99.1 test --locked --manifest-path Fiberish.Netstack/Cargo.toml \
    control_native_official_transport_only -- --ignored --nocapture
unset TS_OFFICIAL_CONTROL_PUBLIC
```

This verifies the official public transport from the Native test process, not a
browser-origin registration or authorization. Completing real login still
requires an authorized user to follow Tailscale's official login link.
Do not disable TLS verification or use another person's account/preauth key.

## Explicit control-session lifecycle

The existing `startControlSession / poll / netmap / stop` JS surface and
event numbers remain compatible with the Headscale qualification harness.
`AuthNeeded` now leaves the Noise/H2 connection open; subsequent idle polls
do not automatically issue more register requests.

```text
Connecting
  -> AuthNeeded (explicitly copy and validate AuthURL)
  -> continueAuthorization() (same control handle: Followup)
  -> Authorizing (local JS state, idle polls remain Authorizing)
  -> Registered (MachineAuthorized=true, no AuthURL)
  -> Netmap
```

A server can request another interactive authorization; the caller must
deliberately resume it, rather than start an unbounded retry loop.
An AuthURL remains pending even if MachineAuthorized=true. Rejected or
expired nodes, malformed responses, unsupported Tailnet Lock signatures and
disconnection fail closed, without attaching any guest.

The additive ABI is:

```c
int32_t fiber_ctl_auth_followup(size_t handle);
```

`ContinueControlAuthorization` exposes this through the managed worker.
No authorization URL is provided to this method from the page: Rust uses
only the URL previously received from the authenticated server. The
separate `CopyControlAuthUrl` export is intentionally sensitive and
must never be put in status JSON, logs or saved settings.

Fresh interactive identities (empty imported identity and empty preauth key)
request ephemeral registration. Existing explicit fixture preauth/imported
identities retain their previous non-ephemeral semantics. The product
adapter never calls private-key export or persists an identity, and local
stop closes the session. This asks the server for ephemeral cleanup; it
is not a guarantee of synchronous server-side device removal.

## Product adapter contract

`Podish.Browser/frontend/src/tailscale-login.js` is a separate login
controller for later product integration:

1. Call `beginTailscaleLogin(client, {hostname, signal})` only when a
   device is not running. Key discovery uses the fixed official HTTPS
   endpoint, no redirects, credentials or caching.
2. Poll the returned object (`poll(250)`) sequentially. Ordinary
   state contains only safe status/reason, not the account credentials,
   authentication link, server body or raw transport error.
3. When `AuthNeeded`, deliberately obtain `authorizationUrl()`. Present
   the validated link as an explicit user action with
   `target="_blank" rel="noopener noreferrer"` and no analytics.
   Only the exact HTTPS `login.tailscale.com` and
   `controlplane.tailscale.com` origins are permitted (no credentials,
   fragment, or non-default ports).
4. After the user opens the link, call `followup()`, then poll again.
   Login times out if it does not progress (30 s during initial
   registration/map; 10 min interactive). Call `stop()` to disconnect,
   close a pending transport and discard the local session.
5. `Netmap` permits `netmap()` and `getControlSession()`. This is
   a control-plane result, **not** permission to use the guest data plane.
   Any `MapChanged` invalidates the current snapshot; stale or
   disconnected sessions cannot be used through the product adapter.

All product connection actions must still be separate from device launch
until the route and packet-filter lifecycle is implemented. The Release
`PODISH_QUALIFICATION` restrictions remain unchanged.

## Tests and outstanding gates

Ran with Rust 1.99.1:

- Full qualification-mode Rust tests: 45 passed, 0 failed, 2 ignored
  integration probes. The new paired Noise/H2 tests decode actual
  request bodies for initial/followup/map and verify fixed node identity,
  no preauth key in followup, pending retries and invalid outcomes.
- Opt-in official transport-only probe: 1 passed.
- Node `frontend/test/tailscale-login.test.js`: 7 passed;
  `tests/browser/control-sab.test.mjs`: 2 passed.

The rebuilt qualification WASM publish
`artifacts/andish-browser-qualification/wwwroot` (shared memory audit
37/37) also passed the new real Chrome control test:

```sh
python3 tests/tailnet/chrome-live-control.py \
  artifacts/andish-browser-qualification/wwwroot \
  --headscale /path/to/sha256-verified/headscale
```

The test uses a disposable **local** Headscale 0.29.8 database, loopback
ports distinct from the earlier fixture, and a local Chrome certificate
SPKI pin. It registers one local test peer, then opens a second session
with no preauth key. The states are:

- peer: `Connecting → Registered → Netmap`;
- second session: `Connecting → AuthNeeded`;
- after local fixture authorization: `Registered → Netmap`.

The test explicitly follows up using the same control handle, then creates
the strict live relay and observes its revocation when the fixture peer
is deleted. This qualifies the Rust/managed/JS followup binding in a real
isolated browser session. Actual *official* interactive authorization
and authenticated netmap are still untested and require a consenting
test user. No Tailscale password, account or auth URL is logged in
the public preflight.

Remaining separate qualification: live control stream during guest run,
applicable ACL/PacketFilter policy, route/key withdrawals and termination
on loss/staleness, DERP/DNS handling, and explicit user choice of an
approved online exit node. Do not remove the Release data-plane gate
merely because the login controller reaches Netmap.


## Qualification UI and release gate

Open the Android device library with `?devices=android&tailnet-qualification=1`
(or add `?tailnet-qualification=1` to the dedicated Andish entry). The panel
checks the managed `QualificationToolsEnabled` capability **before** opening
a Tailscale control connection. A Release runtime has no interactive route
in its ordinary UI, and refuses this explicit test entry before any request
to Tailscale. On a qualification runtime, the user deliberately opens the
official authorization link, continues authorization, selects a Tailnet-only
route or an online advertised exit node, and waits for the strict live relay
to accept the policy. The guest uses the same owner-worker; it never silently
falls back to a different route if the selected connection fails. Cancellation
terminates the local session and discards the in-memory authorization link.

Actual local Chromium verification against both the historical Release runtime
with the new frontend and a fresh Release publish confirmed that the normal root hides the qualification
panel, and attempting the explicit qualification entry reports that live
routing is unavailable **with zero Tailscale HTTP requests**. This is a
Release negative test, not a positive official-account registration or data
plane acceptance.
