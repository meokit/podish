# Independent Tailscale networking

Podish creates a temporary Tailscale device for each login. Users authorize
it on the official Tailscale page. Host networking does not use this device.

## Browser (Linux terminal and Android)

The normal Browser Release includes live DERP routing. Build it with the
shared CoreCLR toolchain:

```sh
. scripts/podish-env.sh
python3 Podish.Browser/scripts/shared_toolchain.py \
  --root "$PODISH_TOOLCHAIN/browser-shared" --jobs 4 publish \
  --out "$PODISH_ARTIFACTS/browser-tailnet"
```

The Linux terminal and the Android emulator both offer **Sign in with
Tailscale** under **Settings** while the guest is running. Android also
offers it on the welcome screen. Linux can open Settings before automatic
boot with `?network=tailscale`.

Open the official authorization link, select **Continue after authorization**,
and choose **Tailnet only** or an approved online IPv4 exit node. The guest
uses WireGuard over DERP WebSocket. The built-in DNS address stays stable
across logins. Each authenticated session supplies its resolver settings.

If the control connection or DERP relay closes, the guest continues running
and the page shows **Tailscale disconnected**. Use **Sign in again** to
authorize and reconnect the same guest. Applications can open fresh network
connections once the relay is ready. **Disconnect Tailscale** ends the
connection without shutting down the guest.

The [live policy](browser-tailscale-live-policy.md) controls which IPv4
TCP/UDP traffic the relay can forward. Policy withdrawal clears queued
traffic and closes routed TCP sessions while preserving the guest. The
deployment audit allows the live relay and still catches qualification-only
probes and snapshot relay exports.

## Native (macOS / Linux)

The Native preview embeds [tailscale-rs](https://github.com/tailscale/tailscale-rs)
(version 0.7.1, pinned in Cargo.lock) through Fiberish.Netstack. It uses the
library's userspace TCP/UDP sockets and Tokio runtime, not the host's
Tailscale CLI, daemon, state, auth key, interface or kernel routes.
The dependency is absent from Browser/WASM builds.

Build with:

```sh
. scripts/podish-env.sh
dotnet publish Podish.Cli/Podish.Cli.csproj -c Release -m:1 \
  -p:PodishNativeTailnet=true -o "$PODISH_ARTIFACTS/native-tailnet"
```

Then explicitly opt in when launching a guest:

```sh
Podish.Cli run --rm --network private --tailscale -it IMAGE /bin/sh
# Native Android launcher, using your existing profile and image:
Podish.Cli android-run --config device.json --image IMAGE --tailscale
```

A host-side authorization URL is printed before starting the guest; open it
with your own account. The library follows up on its same device identity.
Unsuccessful or timed-out authorization does not start a guest. A request
combining `--network host` with `--tailscale` is rejected before login.
`PodishRunSpec.Tailscale` provides the same opt-in in the managed API, with
an optional non-serialized `TailscaleAuthorization` host UI callback.

Routing: after the existing private egress security policy, IPv4
`100.64.0.0/10` destinations use the embedded Tailnet transport (the library
must see the destination peer in its live map). A rejected or unavailable
Tailnet flow returns an error; it is never retried as a host socket.
Other destinations keep the existing Native private egress NAT; namespace
local loopback and listener semantics are unchanged. Each connection uses
bounded queues and cooperative nonblocking read/write/poll; each UDP flow
only accepts replies from its exact remote endpoint.

Scope: outbound IPv4 TCP/UDP to peer addresses. Use peer IP addresses; the
pinned upstream library does not implement MagicDNS, split DNS, subnet
routers, exits or Tailnet Lock. TCP half-close is not implemented by
upstream; shutdown-send reports EOPNOTSUPP, while close releases the flow.
Public Internet traffic still uses the ordinary private NAT and DNS.
Automatic resolver selection excludes the host's Tailnet resolver addresses;
explicit `--dns` remains available for ordinary DNS. macOS arm64 was built/tested;
Linux is supported by the upstream library but is not exercised here.
The optional macOS Rust build defaults to deployment target 14.0 (override
`MACOSX_DEPLOYMENT_TARGET` when building).
Windows/iOS builds have an unavailable capability stub. Without the build
property, attempting `--tailscale` fails rather than using host Tailscale.

This is a preview, not qualified production VPN support. Upstream
tailscale-rs itself is experimental and advises against production use.
Neither full authenticated official account login nor sustained official
Tailnet data transfer has been verified by automated tests.

## Regression tests

```sh
cargo test --locked --manifest-path Fiberish.Netstack/Cargo.toml \
  --features native-tailnet,browser-tailnet
cargo test --locked --manifest-path Fiberish.Netstack/Cargo.toml
cargo test --locked --manifest-path Fiberish.Netstack/Cargo.toml --features qualification
node --test Podish.Browser/frontend/test/tailscale-login.test.js \
  Podish.Browser/frontend/test/tailscale-worker-handoff.test.js tests/browser/control-sab.test.mjs
python3 tests/browser/tailscale-settings.py "$PODISH_ARTIFACTS/browser-tailnet/wwwroot"
python3 tests/tailnet/chrome-live-control.py "$PODISH_ARTIFACTS/browser-tailnet/wwwroot" \
  --headscale /path/to/sha256-verified/headscale --guest
dotnet test Fiberish.Tests/Fiberish.Tests.csproj -c Release -m:1 \
  -p:PodishNativeTailnet=true \
  --filter 'FullyQualifiedName~PrivateEgressNatTests|FullyQualifiedName~AndroidDeviceConfigTests|FullyQualifiedName~ResolveEffectiveSpec_PreservesTailnetOptInAndHostCallback|FullyQualifiedName~RuntimeRejectsHostTailnetBeforeStartingAnyLogin'
```

The Native tests include TCP/UDP no-fallback, public NAT preservation and
policy-before-overlay routing checks; Rust tests cover bounded queue handling,
live policy revocation and the existing protocol fixtures. They do not create
an external account or rely on a host network daemon. The Chromium settings
probe intercepts key discovery rather than contacting the official service.
The local Headscale fixture covers interactive authorization, live DERP,
control loss, reauthorization inside the same running guest, and peer
withdrawal. The probe uses a disposable account and an AArch64 Linux guest.
