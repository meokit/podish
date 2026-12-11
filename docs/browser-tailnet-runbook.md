# Browser Android 13: tailnet and IPv4 exit-node qualification

This runbook reproduces the **explicit debug path**, not an always-on VPN
product. It uses a real Android 13 userspace shell in Chrome, a Rust control
session, WireGuard over DERP, and an official Tailscale userspace exit node.
The measured result is HTTP over TCP to `1.1.1.1:80` and a direct DNS query
over UDP to `8.8.8.8:53`. It does not qualify Android WebView, Launcher or
arbitrary domain browsing through the exit node.

See the [design and measurements](browser-tailscale-derp-design.md) (§12–14)
for the control, peer data plane, and exit-node results.

## Prerequisites

From the repository root on macOS arm64:

- Python 3 with Playwright, installed Google Chrome, and Zig for the small
  AArch64 Linux DNS probe. The Browser test serves the page with COOP/COEP
  for the shared-memory worker.
- Installed Go 1.25.6 (tested), the pinned official Tailscale v1.92.5 module
  in `tests/tailnet/official-echo/go.mod`, and access to the Go/module
  downloads and Headscale release download for the first build.
- The qualified shared CoreCLR Browser toolchain; Rust stable 1.99.1 with
  `rust-src` and `wasm32-unknown-emscripten`. The Browser build helper sets
  the shared-memory atomics, build-std and non-legacy exception handling
  configuration. Do not substitute a stock non-shared WASM publish.
- A prepared ARM64 Android 13 Browser image with `image.json`, indexes and
  blobs. See [Android image build](../android/README.md) and
  [Android guests](android13-guests.md). The measured image was
  `localhost/podish-redroid13:stage2-browser`, prepared at
  `artifacts/fixtures/browser-image/image.json`. Supply your own path in
  `IMAGE_JSON` if you prepare a different one.

```sh
. scripts/podish-env.sh
rustup component add --toolchain stable rust-src
rustup target add --toolchain stable wasm32-unknown-emscripten
export RUSTUP_HOME="${RUSTUP_HOME:-$HOME/.rustup}"
export CARGO_HOME="${CARGO_HOME:-$HOME/.cargo}"
IMAGE_JSON=$PODISH_ARTIFACTS/fixtures/browser-image/image.json
OUT=$PODISH_ARTIFACTS/browser-publish
TAILNET=$PODISH_ARTIFACTS/tailnet
TOOLCHAIN=$HOME/.podish/toolchain/browser-shared
```

`scripts/podish-env.sh` is the single source of truth for these locations;
source it before every build or test command in this runbook. It sets
`DOTNET_ROOT` to the pinned SDK under `$HOME/.podish/toolchain`, and points
`PODISH_ARTIFACTS`, `DOTNET_CLI_HOME` and `TMPDIR` at the gitignored
`artifacts/` tree inside the repository.

Use an isolated, authorized test fixture. The credentials and certificate
private key live under `artifacts/tailnet/` (mode 0700); do not copy that
directory into a publish or commit. No root, kernel TUN, global DNS, system
Tailscale daemon, or system trust-store changes are needed. Every script
takes `PODISH_TAILNET_DIR` as an override when two fixtures must coexist.

### Durable state

Nothing this runbook creates belongs in `/tmp`: macOS prunes unused entries
there and a reboot clears all of them, which previously destroyed the pinned
SDK, the Android fixtures and every captured evidence directory at once.
State is split by lifetime:

| Path | Lifetime | Contents |
|---|---|---|
| `$HOME/.podish/toolchain/dotnet-<version>/` | Until the pin changes | Pinned host SDK from `global.json` |
| `$HOME/.podish/toolchain/browser-shared/` | Until the pin changes | Qualified shared CoreCLR Browser toolchain |
| `artifacts/tailnet/` | Disposable, mode 0700 | Headscale binary, SQLite, Noise/DERP keys, TLS key, preauth key |
| `artifacts/tailnet/official-peer/` | Rebuildable | Official `tailscaled` build, isolated state and daemon socket |
| `artifacts/browser-publish/` | Rebuildable | Browser publish and audit |
| `artifacts/fixtures/` | Rebuildable/receivable | Prepared Android images and rootfs tarballs |
| `artifacts/evidence/` | Kept for the record | Screenshots, logs, `result.json` per qualification |

`artifacts/` is gitignored. Rebuild in this order, because each step needs
the previous one:

1. `. scripts/podish-env.sh`.
2. Shared toolchain: `python3 Podish.Browser/scripts/shared_toolchain.py
   --root "$TOOLCHAIN" --jobs 4 bootstrap`, then `verify`. The host SDK is
   pinned by `global.json` with `rollForward: disable`, so a stock SDK
   cannot build this tree at all. See
   [shared toolchain](browser-shared-toolchain.md).
3. Headscale and DERP: `tests/tailnet/start-headscale.sh`. It downloads and
   SHA-256 verifies its own v0.29.8 release, so no cached binary is needed.
4. Official exit node: `tests/tailnet/official-exit/build.sh`.
5. Browser publish, section 3 below.
6. The prepared Android image at `artifacts/fixtures/browser-image/image.json`
   is the one input this runbook does not rebuild; re-prepare it per
   [Android image build](../android/README.md).

Evidence directories named in the design document are historical records of
what was measured on a machine using temporary directories; those specific
paths are not re-readable. New evidence goes under `artifacts/evidence/`, and
the selected conclusions (WebView screenshots, software-display preflight,
terminal delivery, release export checks, DNS controls) are archived with
sha256 and reproduction commands in
[`docs/tailnet-verification-evidence/`](tailnet-verification-evidence/README.md).

## 1. Start Headscale and the official exit node

```sh
tests/tailnet/start-headscale.sh
tests/tailnet/official-exit/build.sh
```

Headscale v0.29.8 listens on `https://localhost:18443` and provides embedded
DERP region 999. The fixture generates a short-lived reusable preauth key
in a private file. See the [fixture README](../tests/tailnet/README.md) for
its lifecycle. The official exit build copies the pinned Go module to
a disposable directory and adds only a fixture-specific TLS trust-anchor
initializer. This is needed for the local self-signed certificate on
Darwin: it uses normal X.509 validation and process-local fallback roots,
not a verification bypass. It does not alter official forwarding code.

In a separate terminal, keep the exit fixture running:

```sh
tests/tailnet/official-exit/start.sh
```

This runs official `tailscaled` with `--tun=userspace-networking`,
an isolated state file and socket, then runs `tailscale up` with
`--advertise-exit-node --accept-dns=false --accept-routes=false` and
the private preauth key file. Expect:

```text
OFFICIAL_EXIT_READY IPs=['100.64.0.21', 'fd7a:115c:a1e0::15'] publicKey=nodekey:...
```

Addresses and node IDs are allocated by Headscale; do not hard-code the
measured example. The fixture requires no host routing changes. Use this
daemon rather than the TCP-only `tsnet` echo fixture in §13: advertising
an exit route with tsnet alone did not enable generic forwarding in the
measured version (no matching listeners).

## 2. Approve the advertised default routes

Back in the first terminal, find the node named `podish-official-exit`
and copy its numeric ID from the isolated Headscale:

```sh
HS=$TAILNET/headscale
CFG=$TAILNET/config.yaml
"$HS" --config "$CFG" nodes list
EXIT_ID=21 # replace with the actual ID
"$HS" --config "$CFG" nodes list-routes -i "$EXIT_ID"
"$HS" --config "$CFG" nodes approve-routes -i "$EXIT_ID" -r '0.0.0.0/0,::/0'
"$HS" --config "$CFG" nodes list-routes -i "$EXIT_ID"
```

Both routes should be Available, Approved and Serving (Primary).
Advertising/approval alone does **not** select an exit on the Browser
client. The test validates the actual client netmap: the selected public
node key must be online, have an approved IPv4 default in `AllowedIPs`,
and be reachable through the chosen relay region. The projected
`ExitNodeOption` is derived from that approved IPv4 route. IPv6 is
advertised in the fixture to match the official exit configuration, but
the Browser client currently forwards IPv4 only.

## 3. Publish the shared-memory Browser build

If the qualified toolchain has not yet been bootstrapped:

```sh
python3 Podish.Browser/scripts/shared_toolchain.py \
  --root "$TOOLCHAIN" --jobs 4 bootstrap
```

Publish to a new directory (the helper will not overwrite an existing
publish). These harness runs need `--qualification`: a Release publish
deliberately does **not** export `RunTunnelPump`, the self-tests, the DERP
probes or the tailnet data plane (`PrepareTailnet…`/`PollTailnetRelay`), and
`shared_toolchain.py publish` runs `check_release_exports.py` to enforce it.
Without the flag `startTailnetRelay` fails with "requires a qualification
build" instead of silently running an unqualified relay:

```sh
python3 Podish.Browser/scripts/shared_toolchain.py \
  --root "$TOOLCHAIN" --jobs 4 publish --out "$OUT/publish" --qualification
```

The helper uses Release, AArch64-only (`FiberGuestI386=false`), baking
preset `1.5m`, `WasmBlockJit=ON`, the pinned shared runtime and composite
ReadyToRun. It verifies the toolchain manifest and runs the shared-memory
audit; expect `PASS: 37/37 shared framework memories`. If reusing an old
checkout's generated StaticWebAssets cache causes a missing Vite hash,
move the stale ignored asset-build caches aside and publish with the
same parameters to a new directory, not a different runtime.

The normal Browser Android device boot defaults to
`browserHwTimeoutMultiplier=5`; set the device preference to 1 for the
unscaled comparison. This product configuration is Browser-only.
The shell qualification below deliberately does not boot the full Android
framework and does not require waiting for Launcher.

## 4. Register, select the exit node and verify actual Android traffic

Run the following while the official exit daemon and Headscale are online.
The script **stops the isolated exit daemon at the end** as a negative
test. It checks the PID's complete command before sending SIGTERM and
will not stop the system daemon.

```sh
python3 tests/tailnet/chrome-exit-node.py \
  --wwwroot "$OUT/publish/wwwroot" \
  --android-image "$IMAGE_JSON" \
  --exit-stable-id "$EXIT_ID" \
  --host-log "$TAILNET/official-peer/exit-daemon.log" \
  --exit-pid-file "$TAILNET/official-peer/exit-daemon.pid" \
  --out "$OUT/guest"
```

The script builds a small static AArch64 DNS probe and appends a **separate
diagnostic layer** containing that binary and the shell's runtime APEX
symlink. It does not modify the original image. It gets the public
Noise control key over certificate-verified HTTPS. Chrome's
`--ignore-certificate-errors` is confined to this throwaway local test
process, not a deployment setting. The private preauth key is passed
to the control session without printing it. Rust performs the actual
Noise, registration, and map exchange over the Browser control WebSocket.

The explicit worker API is `startControlSession`, poll until
`Registered` / `Netmap`, query `netmap()`, then
`startTailnetRelay(control, 999, selectedPeer.Key)`. Passing no third
argument retains tailnet-only routing. Selection is checked in both JS
and Rust; an unapproved peer is rejected. The test invokes
`StartStoredImageShell` and starts the existing owner worker run loop
after the relay is ready. There is no product exit-selection UI or
automatic exit selection.

The guest runs:

```sh
printf '%s\r\n' 'GET / HTTP/1.1' 'Host: 1.1.1.1' 'Connection: close' '' | \
  /system/bin/timeout 12 /system/bin/toybox nc -w 8 1.1.1.1 80
/system/bin/podish-dns-probe
```

The DNS binary makes an actual UDP A query for `example.com` to
`8.8.8.8:53`. It is not using the Android Java resolver or a host DNS
proxy. The measured successful guest output was:

```text
HTTP/1.1 301 Moved Permanently
EXIT_HTTP_RC=0
DNS_RESPONSE from=8.8.8.8:53 id=0x5044 rcode=0 answers=1 bytes=45 A=198.18.2.175 elapsedMs=3.785
EXIT_DNS_RC=0
```

The A record varied with the network environment: in this measurement
the host's DNS query returned the same synthetic address. The evidence
establishes that a public-address DNS UDP request gets a reply through
the exit, not authoritative DNS correctness or domain browsing.
The benchmark range `198.18.0.0/15` is excluded from default public
routing.

The official daemon's log must show actual forwarding to both targets:

```text
netstack: forwarding incoming connection to 1.1.1.1:80
netstack: startPacketCopy to 8.8.8.8:53 (*net.UDPConn) from *gonet.UDPConn
```

With the same approved online candidate **not selected**, both operations
must time out; `noRoute` increases, `exitIpTx` and `exitIpRx` stay zero,
and the host has no matching forwarding records. After stopping the
selected exit process, both operations must again fail with bounded guest
timeouts. In the measured run, the DERP relay delivered PeerGone reason
0, `exitIpRx` stayed at 5 and the relay itself remained ready. Expect:

```text
nc: Timeout
EXIT_HTTP_RC=1
DNS_TIMEOUT from=8.8.8.8:53
EXIT_DNS_RC=3
PASS real Android public IPv4 HTTP and UDP DNS via selected official exit; unselected and stopped exit fail closed
```

The output directory contains the JSON result with timings, public netmap
fields, counters and official forwarding lines, guest transcripts,
screenshots, and console logs. The measured HTTP command took 837 ms,
DNS command 108 ms (guest UDP exchange 3.785 ms). The controls took about
8.3–8.4 s for HTTP and 6.0–6.1 s for DNS. Command timings include
100 ms harness polling granularity; do not treat them as pure network RTT.

To repeat, restart the isolated exit with `start.sh`; approvals persist
in the fixture database. Use a fresh output directory. When finished,
stop only the fixture with `tests/tailnet/stop.sh` (and stop the exit
foreground process if it is still running). The scripts retain private
state for inspection.

## 5. WebView in the full Android framework (blocked)

Section 4 boots only the Android userspace shell. This section is the
follow-up that boots the **complete framework** and asks a WebView client
app to open a real public site through the selected exit. It is
implemented in [chrome-webview-exit-node.py](../tests/tailnet/chrome-webview-exit-node.py)
and currently **does not reach a rendered page**; the reason is below and
is not a tailnet problem.

```sh
# Guest /dev/kmsg (the only in-guest evidence channel) is only forwarded to
# the page console by a boot-profile build.
python3 Podish.Browser/scripts/shared_toolchain.py \
  --root "$TOOLCHAIN" --jobs 4 publish --out "$OUT/publish-profile" --boot-profile --qualification

python3 tests/tailnet/chrome-webview-exit-node.py \
  --wwwroot "$OUT/publish-profile/wwwroot" \
  --android-image "$IMAGE_JSON" \
  --exit-stable-id "$EXIT_ID" \
  --host-log "$TAILNET/official-peer/exit-daemon.log" \
  --exit-pid-file "$TAILNET/official-peer/exit-daemon.pid" \
  --mode enabled --with-webview --kill-exit-mid-run \
  --out "$PODISH_ARTIFACTS/evidence/webview-tailnet/enabled"

python3 tests/tailnet/chrome-webview-exit-node.py \
  --wwwroot "$OUT/publish-profile/wwwroot" \
  --android-image "$IMAGE_JSON" \
  --exit-stable-id "$EXIT_ID" \
  --mode disabled --with-webview \
  --out "$PODISH_ARTIFACTS/evidence/webview-tailnet/no-exit"
```

The harness appends one diagnostic layer to a copy of the prepared store:
an init service that reports over `/dev/kmsg`, a copy of `/system/build.prop`
with `ro.hw_timeout_multiplier=5` (the product device profile sets this for
the direct export path; `StartAndroidDesktop` does not), and, with
`--with-webview`, the `com.android.webview` provider plus the
`org.chromium.webview_shell` client app taken unmodified from the Native
profile of the same AOSP build. The Browser profile trims both at export
time, and the original image blob is never rewritten.

The exit data plane works from inside the full framework. With the exit
selected, the guest's own `nc 1.1.1.1 80` gets `HTTP/1.1 301 Moved
Permanently`, the daemon logs
`netstack: forwarding incoming connection to 1.1.1.1:80`, and
`exitIpTx`/`exitIpRx` are non-zero. After the isolated exit process is
killed in the same boot the identical guest command returns
`nc: Timeout`. With no exit selected, the same command times out,
`noRoute` climbs, and `exitIpTx == exitIpRx == 0` (measured `noRoute=145`).
The framework reaches `sys.boot_completed=1` in about 167 s and reports
`Ethernet CONNECTED` on `10.88.0.2/24` via `10.88.0.1` with DNS `8.8.8.8`.

WebView itself fails before any request leaves the guest:

```text
PKG|package:/system/product/app/webview/webview.apk=com.android.webview
PKG|package:/system/product/app/Browser2/Browser2.apk=org.chromium.webview_shell
WVU|Can't find service: webviewupdate
AM1|Starting: Intent { act=android.intent.action.VIEW dat=https://example.com/... }
AM1|Status: ok
AM1|LaunchState: UNKNOWN (0)
AM1|Activity: org.chromium.webview_shell/.WebViewBrowserActivity
AM1|WaitTime: 2779
LOG1|E/AndroidRuntime( 1105): FATAL EXCEPTION: main
LOG1|E/AndroidRuntime( 1105): java.lang.RuntimeException: Unable to start activity Com...
    : java.lang.UnsupportedOperationException
LOG1|E/AndroidRuntime( 1105): 	at android.webkit.WebViewFactory.getProvider(WebViewFactory.java:338)
LOG1|ERR1_COUNT=0
```

`am start` returns `Status: ok` while the activity crashes immediately, so
**do not** treat that status as a rendered page. `service list` contains no
`webviewupdate` entry at all, so `WebViewFactory.getProvider()` throws
before it can select the installed provider; the per-site log buffer then
contains no `net::ERR_*` simply because no URL was ever requested.
`services.jar` in the Browser image is byte-identical to the Native image
that reports a valid provider, so installing the provider is not the
missing piece on its own.

A second, independent gap blocks the visual half of the acceptance: the
Browser software-display path presented **zero** frames during the whole
boot (`onFrame` never fired), and every canvas screenshot is a flat image.
Launcher3 is the focused app and the framework is alive, but nothing can be
captured as page content. The earlier full-framework publications in
[the design document](browser-tailscale-derp-design.md) hit the same
rendering gap.

Enabling either path needs product/runtime work, not a runbook change:
the missing `webviewupdate` binder service in the Browser boot, and a
display path that presents guest frames in this configuration. Nothing in
this runbook should be read as a WebView pass.

## Routing and failure contract

The guest stays in a Private/Tunnel namespace. Its owner installs the
guest default route through the existing GuestNetworkState control plane,
which projects it into smoltcp; the exit selection does not change guest
route configuration. The Rust relay selects the longest matching
approved IPv4 prefix. It adds a public-address-only /0 to the explicitly
selected peer, so specific tailnet or subnet routes take precedence.
Unknown tailnet addresses and non-public special address ranges are not
sent through the exit default. IPv4 source/destination translation and
transport checksum updates are performed across the tunnel boundary.
MTU stays 1280, with the same maximum 1312-byte WireGuard data message
before DERP framing.

The guest socket egress guards in
`Fiberish.Core/VFS/NetstackSocketInode.cs` allow host sockets only for
Nat namespaces, not Tunnel. This is the actual guest no-host-NAT-fallback
guarantee; route selection alone is not a kill switch. No matching route,
a disconnected peer, or relay failure means rejection, bounded queuing,
packet loss or guest timeout rather than switching to host networking.
Default-route inbound packets must come from the selected peer and match
an outbound tracked TCP/UDP tuple or ICMP echo flow; the table is bounded
to 256 entries with 120 s idle expiry. This is not a complete stateful
firewall or an implementation of tailnet ACLs.

| Symptom | Check |
|---|---|
| Certificate is not trusted | Verify the local fixture certificate and hostname. The caller sees a control disconnection or TLS failure; do not disable TLS verification in a deployment. |
| Invalid preauth key | Control state is Unauthorized; AuthNeeded instead means interactive login is required. Refresh the private fixture key if expired. |
| Default route advertised but not approved | Check Headscale's Approved and Serving columns; the candidate/selection check rejects an unapproved route. |
| No exit selected | Public guest commands time out and `noRoute` increases; this is intentional. |
| DERP not reachable | Relay setup does not reach Ready; inspect WS connection status, TLS, and DERP logs. |
| Selected peer offline | A new selection rejects the offline candidate. Loss after selection can give PeerGone or WG retry/expiry and guest timeouts; no automatic failover. |
| tsnet listener-only peer | A working tailnet echo or approved /0 is insufficient evidence of forwarding; use the official userspace daemon fixture. |

## Known limitations

- IPv4 public-address exit only, with explicit selection and one relay
  region; no IPv6 data plane, multi-region roaming, direct UDP path or STUN
  hole punching.
- No complete tailnet ACL/packet-filter enforcement. Route ownership
  and bounded exit-reply tracking are limited checks, not a substitute.
  This is an isolated qualification path, not ready for untrusted peers.
- Initial authorized netmap snapshot only. Delta application, route
  revocation propagation, automatic reconnect/backoff, key rotation,
  and exit failover are not complete. Restart the explicit session with
  a fresh map to change the selection.
- **Tailnet DNS is IPv4/MagicDNS-only.** The qualification-only relay now
  installs `100.100.100.100` inside the tunnel and the guest resolver reaches
  it through Android's static link properties (see design §19). Public names
  are forwarded to the netmap resolver through the selected exit; without an
  exit they fail closed while tailnet names still resolve. Split-DNS routes,
  search-domain provisioning, `proxied` ACL semantics, IPv6/AAAA forwarding,
  DoT/DoH and TCP DNS fallback are not implemented.
- **Guest application HTTPS/WebView is blocked.** The complete Android
  framework now boots in Browser and its own traffic traverses the exit
  (section 5), but WebView cannot instantiate because the Browser boot
  exposes no `webviewupdate` binder service, and the software display path
  presents no frames to capture. Full-framework exit selection itself is
  qualified at the guest socket level only.
- Fragmentation/PMTU behavior, sustained throughput, and Browser background
  suspension/resume have not been qualified here.
- The guest fail-closed guarantee is scoped to its Private/Tunnel socket
  path. Browser assets, control WebSockets, and other host-page requests
  are not a VPN. No always-on product configuration or UI is provided.
