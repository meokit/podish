# Browser Android: first HTTPS navigation (Apple)

Investigation started 2026-12-11, from `e6facbc9`. This is a
qualification exercise on an isolated Headscale/official userspace exit
fixture, not a product Tailnet session. It does not require a real user
account or disable guest certificate validation.

## What is actually reproduced

The previous experiments in
[the Tailnet design §17.7–17.13](browser-tailscale-derp-design.md) showed
intermittent errors on example.com and inconsistent Apple rendering,
but did **not** isolate the very first cold Apple navigation.

In this investigation the actual Android Browser2/WebView was launched
only once, directly at `https://www.apple.com/` (no `about:blank` prewarm,
no example.com navigation or retry). The full historical ARM64 Native
image (layer SHA-256
`5e58e5a42c1fa471eb8d71a71387ecaf97186285d61faab8350d9f61a90b0765`,
1,219,522,560 bytes), matching WebView provider and Wayland HAL were
served from an appended test-only layer. The run used the historical
`browser-publish-profile-dns` qualification WASM output, not a publish of
the new socket changes. The original image was not modified.

| Milestone | Actual observation |
|---|---|
| First Wayland frame | 205.867 s |
| Framework | `sys.boot_completed=1`, WebView 109.0.5414.123 installed/ready |
| Network state | active network 100; `PARTIAL_CONNECTIVITY` both before and after 45 s settle |
| First Apple intent | guest epoch 1796973669 (07:21:09 UTC) |
| `am start -W` | timeout, WaitTime 51,380 ms (cold app launch, not page outcome) |
| 45 / 75 s screenshot | Android application splash |
| 105 / 150 s screenshot | real WebView error page at Apple URL, `net::ERR_SSL_PROTOCOL_ERROR` |
| Focus at completion | WebViewBrowserActivity |
| logcat distinct `net::ERR_` | 0 (despite visible failure) |

The failure is reproducible in a genuinely cold app navigation, not just
an inference from application launch time. See the archived
[105 s](browser-android-first-https-evidence/apple-cold-105s.png) and
[150 s](browser-android-first-https-evidence/apple-cold-150s.png) canvas
screenshots, [selected result JSON](browser-android-first-https-evidence/apple-cold-result.json)
and [desensitized exit timeline](browser-android-first-https-evidence/apple-cold-exit.txt).
Raw evidence is retained under `artifacts/ssl-first-visit/cold-apple-before/`.
The guest probe finished; the historical publish did not respond to the
optional display-diagnostics RPC. The result was preserved by interrupting
that RPC, then stopping only the test process. The harness now bounds
this optional RPC and writes the result before it runs.

**Narrower causal evidence:**

- The guest's wall epoch aligned with the host, not a stale build-time
  clock, and its trust store contained 126 certificates.
- The guest's earlier `ping` resolved Apple to 23.215.188.247. The
  *actual first WebView navigation* reached the exit as two TCP flows
  to 140.206.210.204:443, at 15:22:02 local time. Both closed about
  22–25 s later; the exit logged shutdown on a socket that was not
  connected. That shutdown log is not proof of which side initiated
  the closure.
- Normal host TLS to the same observed 140.206.210.204 address, specifying
  `www.apple.com` as the HTTPS host, verified the server certificate
  and returned HTTP 200. This rules out a persistent inability of this
  exit host to reach that specific address at that time, not all CDN/DNS
  variability.
- The guest connected far enough that the official exit saw forwarding,
  so this is not simply “no route”. There is no per-flow guest connect /
  first I/O outcome in the historical publish. We must not attribute
  the SSL error to the CA store, TLS protocol implementation, packet
  transport or Chromium's startup callbacks without that evidence.
- [Aggregate relay counters](browser-android-first-https-evidence/apple-cold-relay-stats.json)
  preceding the first intent and final focus show exit Tx 184→230,
  exit Rx 101→155, noRoute unchanged at 25, one additional
  exitFlowRejected (2→3), and zero invalid, engineErrors, queueRejected
  or rxBackpressure throughout those snapshots. These are totals for
  all guest traffic, so the rejected flow cannot be attributed to Apple.

## Independently reproduced socket defect and regression

The managed smoltcp socket path used by Browser raw-IP tunnels reported
successful `getsockopt(SOL_SOCKET, SO_ERROR)` (errno 0) after a rejected
nonblocking connect, even though the readiness monitor reported
`POLLERR`. A Chromium-style asynchronous caller cannot distinguish a
successful connection from that failed handshake through SO_ERROR.
The host NAT/egress path already latches its connect result.

A deterministic local regression connects from one TunnelNetstack
namespace to another, wholly local namespace without a listener. The
peer naturally emits the refusal; there is no external host traffic.

- Before the change: `Tunnel_NonblockingConnectRefusedByPeerReportsSocketErrorOnce`
  failed **expected 111 / actual 0**, the other nine tests passed.
- After the change: the smoltcp socket retains the failed connection
  result until the first SO_ERROR or first I/O consumes it. Querying
  twice does not relatch it. Both poll-first and direct query are tested,
  as are first I/O consumption and the successful-peer counterpart.
  Blocking connect keeps reporting its error directly. The existing
  backend exposes TCP states rather than explicit refusal vs timeout
  causes, so this uses the already established blocking-connect
  ECONNREFUSED convention for an unsuccessful handshake; it does not
  claim to classify all TCP close causes.
- Measured .NET regression: **131/131 passed, 0 skipped** for
  TunnelNetstackTests, SocketSyscallTests, NetstackSocketOptionTests and
  PrivateEgressNatTests.

The defect is real, but **not yet proven to be the cause of the Apple
SSL page above**. That requires another measured navigation and its
socket timeline. Fixing only this independent semantics defect is not
grounds for declaring public HTTPS solved.

A second independent Linux stream-semantics defect was verified while
investigating the response path. The raw-IP smoltcp receive path
accepted `MSG_PEEK` but unconditionally called the consuming
`recv_slice`. In a local connected pair, the peer sends 8 known bytes;
the guest peeks 4 then peeks 8. Old behavior returned only the remaining
4 on that second peek (expected 8). A TLS caller that peeks at the next
record could lose part of the record in this implementation.

The fix adds a separate `fiber_tcp_stream_peek` ABI using smoltcp's
non-consuming `peek_slice`, and selects it only for stream MSG_PEEK.
The test checks repeated peek bytes, continued POLLIN readiness, the
subsequent full consuming receive and EAGAIN on an empty nonblocking
peek. This does not claim datagram or host-NAT peek semantics.
After this independent fix, including the opt-in tracing wrappers:
**132/132 .NET tests passed**; Rust default **51 passed, 2 ignored**,
qualification **54 passed, 2 ignored**, no failures. It is not treated
as the observed SSL cause until a WebView socket timeline shows actual
positive-byte MSG_PEEK or a corresponding controlled A/B result.

## Targeted, opt-in navigation diagnostics

The harness `tests/tailnet/chrome-webview-exit-node.py` now supports:

- `--site1 https://www.apple.com/ --cold-webview --first-only` to isolate
  the first WebView navigation. It waits after a cold Activity timeout,
  skips later navigation and ancillary shell public-network probes,
  and captures the final canvas. This keeps screenshot attribution within
  the same intent rather than labelling a frame from a subsequent retry
  as the first page.
- A time-stamped guest navigation marker and selected connectivity
  events from the events log buffer.
- `--client-src` for the source client matching an older WASM publish.
- `--query 'imageCache=off&fuseProfile=1&strictIdentityCaps=1&networkProfile=1'`
  in a newly built qualification publish. `NetstackSocketInode.NetworkProfile.cs`
  records just TCP port 443 within the Browser tunnel: endpoint pair,
  PID/UID/TID, socket mark, connect result, TCP state transition, first
  read/write counts and signed errno, SO_ERROR, poll and shutdown/close.
  No guest payload bytes, TLS data, headers, passwords or keys are
  captured. No profile allocation when disabled; at most 4096 records
  per WASM runtime and at most 16 I/O records in each direction per
  profiled socket. The harness saves `network-profile.txt` separately from
  the potentially large worker log so the first flow is not lost in
  boot logging.

The fixture HTTPS control is independent of Apple/CDN reachability:
build the existing `official-echo` Go fixture, use its allocated IPv4
address from the isolated Headscale, then generate an ephemeral fixture
CA/leaf with `tests/tailnet/https_fixture.py`. The HTTPS fixture server
listens on that local tailnet node at port 443. Run the same harness once
at `https://<fixture-IP>/first-visit` with `--https-fixture-ca
<fixture-dir>/root.pem --cold-webview --first-only`. Only the public
fixture root certificate enters the disposable Android CA directory
under its legacy subject hash. The script refuses certs for unrelated
public hosts and rejects private key material or a leaf certificate as
a CA. Neither host system trust nor an original/production image is
altered. Host Chrome pins the one local Headscale transport cert SPKI
instead of globally ignoring certificate errors.

Positive controlled HTTPS evidence requires both `HTTPS_RX` at the
fixture server (TLS version, WebView UA, request path) and the guest
canvas showing `PODISH_HTTPS443_MARKER`; Activity success or a nonuniform
canvas alone is not enough. A local-tailnet HTTPS success would not by
itself qualify the separate public exit route.

Python harness+CA tests: **27/27 passed** (including rejection of an
unrelated host/private key/leaf-as-root and correct-host vs wrong-host
verification). The official peer fixture Go build passed.

## Controlled HTTPS result — the same visible error after TLS succeeds

The independent fresh guest used the same historical Native image,
historical qualification publish and WebView provider, with one extra
test CA entry (guest trust store count 127 vs 126). The target was
`https://100.64.0.3/first-visit`, a fixture peer on the isolated
Tailnet, not a public CDN and not the public exit route. No prewarm
or retry was performed.

At 15:36:57 local time, the fixture **completed TLS 1.3** and
[recorded a GET of /first-visit from the actual Android WebView UA](browser-android-first-https-evidence/controlled-https-server-request.txt).
However, the guest's [150 s canvas](browser-android-first-https-evidence/controlled-https-cold-150s.png)
showed **the same `net::ERR_SSL_PROTOCOL_ERROR`** (also visible at
105 s), not the expected response marker.

This observation narrows the defect beyond the earlier Apple-only
report: it is not specific to Apple's CDN, public DNS or the exit
forwarder's external socket, and at least one TLS handshake and
request for the precise failing URL completed. The visible error could
be a response-read / subsequent connection problem; without correlating
the guest socket timeline we cannot claim the exact packet or frame
that caused Chromium's error. This controlled run is a **failure** of
first-page rendering despite successful server-side TLS and receipt of
the request; it is not an HTTPS pass.

## New-publish profile: incorrect consuming peek on the failing TLS socket

The first integrated qualification publish (`andish-browser-qualification`)
includes the SO_ERROR fix and opt-in socket profile, but intentionally
predates the MSG_PEEK changes. The same controlled HTTPS URL, fresh
guest and test CA reproduced the error once more
([105 s screenshot](browser-android-first-https-evidence/controlled-peek-before-105s.png)).

The [target socket flow](browser-android-first-https-evidence/controlled-peek-before-flow.txt)
and [matching server log](browser-android-first-https-evidence/controlled-peek-before-server.txt)
identify the exact flow: guest `10.88.0.2:49294 -> 100.64.0.3:443`,
server peer `100.64.0.5:49294` after the tunnel source-IP rewrite.

1. Nonblocking connect returns EINPROGRESS, then state advances from
   SYN_SENT (2) to ESTABLISHED (4), poll writable, SO_ERROR=0.
2. Initial 1-byte MSG_PEEK calls return EAGAIN (no buffered data).
   Ordinary socket reads of 996 and 61 bytes occur during TLS setup, and the server
   subsequently records TLS 1.3 + HTTP/2.
3. **Four consecutive 1-byte `recv(flags=0x2, rc=1)` calls** occur
   after the TLS handshake. In this frozen binary, each of those
   MSG_PEEK calls is an actual consuming read; the deterministic
   regression proves this broken behavior independently.
4. The server logs GET /first-visit with matching remote port 49294
   and accepts 166 response-body bytes (write error nil). The guest
   then receives just 62 bytes on an ordinary read, sends 24 bytes
   and closes. The visible result is ERR_SSL_PROTOCOL_ERROR.

This is direct evidence of stream corruption on the controlled
failing flow, rather than an unsuccessful TCP connect or certificate
validation. The next qualification publish includes the
non-consuming peek change; a same-fixture fresh navigation with the
same image and intent is needed to validate the functional correction. The old
Apple-only trace did not contain syscall metadata, so do not infer
that every public-host SSL error has this same cause.

## Fixed-publish A/B result

The second integrated qualification publish
(`andish-browser-qualification-peek`) includes the new ABI and uses
the same Native image, Wayland HAL, WebView provider, exact test CA
and HTTPS fixture server. The URL and cold first-only intent are
unchanged. The trace matches the server flow by guest-side
`10.88.0.2:49314 -> 100.64.0.3:443` and peer-side
`100.64.0.6:49314`.

| Controlled first WebView HTTPS | Before MSG_PEEK correction | After correction |
|---|---|---|
| TCP / TLS setup | ESTABLISHED, SO_ERROR=0; TLS 1.3 / HTTP/2 | ESTABLISHED, SO_ERROR=0; TLS 1.3 / HTTP/2 |
| Four 1-byte peeks after TLS setup | Each returns 1 and erroneously consumes bytes | Each returns 1 without consuming bytes |
| Ordinary receive after peeks | **62 bytes** | **66 bytes** — exactly the four formerly lost |
| Additional receive | Guest closes after SSL error | Ordinary receive transfers another 289 bytes |
| Server | GET /first-visit, 166 response-body bytes accepted | GET /first-visit, 166 response-body bytes accepted; second GET /favicon.ico on the same connection |
| 105-second guest screenshot | ERR_SSL_PROTOCOL_ERROR | **PODISH_HTTPS443_MARKER** rendered with full response text |

The fixed result is directly supported by the
[guest canvas](browser-android-first-https-evidence/controlled-peek-fixed-105s.png),
[target socket timeline](browser-android-first-https-evidence/controlled-peek-fixed-flow.txt)
and [server request/response log](browser-android-first-https-evidence/controlled-peek-fixed-server.txt).
The 75-second fixed screenshot still had a blank page area; the gate is
the visible marker at 105 seconds, not an Activity return code, URL
bar color, or nonuniform canvas.
The marker remained visible at [final focus/capture](browser-android-first-https-evidence/controlled-peek-fixed-final.png).
The test completed normally (guest boot and probe completed, focused
WebView, 164 total network-profile events); the corresponding selected
[before JSON](browser-android-first-https-evidence/controlled-peek-before-result.json)
and [after JSON](browser-android-first-https-evidence/controlled-peek-fixed-result.json)
are archived. The optional display diagnostic RPC timed out after its
bounded wait, independently of the successful visible page. The
isolated Headscale, echo and exit fixture processes were stopped after
the run; raw evidence and disposable state remain local.

**Confirmed mechanism:** The emulator's consuming implementation of
Linux `MSG_PEEK` discarded bytes from an established TLS stream;
subsequent ordinary reads lost those bytes and the client reported
`ERR_SSL_PROTOCOL_ERROR`. The four-byte difference is observed on the
same controlled HTTPS response before/after the corrected ABI, and
the cold first page now renders without a refresh or any TLS
verification relaxation. This is a confirmed cause and correction of
the reproduced first-HTTPS failure in the Browser guest, and a strong
explanation of the identical initial Apple error. The original
Apple.com error was reproduced directly, but a new public Apple cold
navigation was not run after the fix; public CDN/exit variability
remains a separate future qualification check.
