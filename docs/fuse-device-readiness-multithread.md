# Real Alpine FUSE device readiness and libfuse3 multithread gates

These independent normal-ABI tests validate the guest Linux FUSE character
device transport, not just pathname semantics. They use only synthetic
read-only data in their own guest mount; they do not test malformed protocol
packets, application permission circumvention, Android, or other device state.

## Probe and bounded runner

- `tests/storage/fuse-abi/alpine-fuse-readiness.c`: a small conforming guest
  FUSE daemon using Linux UAPI structs, an isolated mount and one known
  synthetic file. The mount queues INIT; `poll(POLLIN|POLLOUT,0)` reports
  readable and writable; after reading INIT/replying the empty nonblocking
  device returns EAGAIN, reports no read readiness and continues reporting
  writable. A child deliberately waits 100ms before stat; the parent must
  wake from blocked poll or epoll, service normal LOOKUP/GETATTR, and verify
  the child read valid metadata. Device unmount must report error readiness.
  Seven normal cases overall: poll, epoll (level), EPOLLET, EPOLLONESHOT with
  explicit rearm, clone, shared-fd multithread and clone-fd multithread.
- For EPOLLET/EPOLLONESHOT, the immediate second epoll wait before consuming
  INIT must return no duplicate event. The one-shot wait is explicitly
  rearmed after each serviced request.
- Clone uses the Linux `FUSE_DEV_IOC_CLONE` ioctl with an independently
  opened `/dev/fuse`, closes the original descriptor, and services a
  subsequent pathname lookup through its surviving cloned device descriptor.
  Unsupported clone is explicitly reported with exit code 77 (not counted
  as a pass).
- `alpine-libfuse-mt.c` is a real libfuse3 high-level filesystem exposing
  four distinct immutable fixture files. Four separate guest clients read
  them concurrently and verify all content. The daemon runs its default
  **multithreaded** loop (`-s` deliberately absent), with max_threads=4.
  Callback telemetry obtains guest TIDs and tracks concurrent reads while
  each read has a bounded 100ms scheduling wait. PASS requires at least
  two distinct actual TIDs, two concurrently active callbacks, four reads,
  and successful mount/exit. The clone variant requests `-o clone_fd` and
  rejects libfuse's fallback warning (the daemon cannot silently substitute
  the shared-fd loop).
- `run-fuse-abi.py` runs every phase in a new independent Native data volume
  or a fresh Browser worker with its own volume ID under an ephemeral
  loopback origin. Positive checks require exact marker lines as well as a
  zero guest exit code. Every phase has a host deadline (default 30s,
  bounded 5–120s) and logs are retained outside git.

## Reproduction

Use the existing verified Alpine 3.22.0 aarch64 libfuse3 fixture with
`/mnt/fuse` available and the inspected libfuse3 runtime and dev packages
(3.16.2-r1). Compile these two probes using Zig; the libfuse3 development
sysroot is the same one used by the existing fixture.

```sh
zig cc -target aarch64-linux-musl -static -O2 -Wall -Wextra -Werror \
  tests/storage/fuse-abi/alpine-fuse-readiness.c -o /tmp/fuse-readiness
zig cc -target aarch64-linux-musl -dynamic -pthread -O2 -Wall -Wextra -Werror \
  -I "$FUSE_SYSROOT/usr/include/fuse3" -L "$FUSE_SYSROOT/usr/lib" \
  tests/storage/fuse-abi/alpine-libfuse-mt.c -lfuse3 -o /tmp/libfuse-mt
python3 tests/storage/fuse-abi/prepare-fuse-abi.py "$LIBFUSE_IMAGE" \
  /tmp/fuse-readiness /tmp/libfuse-mt /tmp/fuse-abi.tar
# Import in a fresh disposable store directory using the built CLI.
podish import /tmp/fuse-abi.tar localhost/alpine-fuse-abi:3.22.0
```

The fixture prep copies and validates the trusted parent TAR's SHA256 and
appends exactly two test binaries; it never changes the parent image.
Pass the imported prepared OCI directory to both runners:

```sh
python3 tests/storage/fuse-abi/run-fuse-abi.py \
  --dotnet /path/to/dotnet --cli /path/to/Podish.Cli.dll \
  --image "$ABI_IMAGE" --out /tmp/fuse-abi-native
python3 tests/storage/fuse-abi/run-fuse-abi.py \
  --wwwroot /path/to/published/wwwroot \
  --image "$ABI_IMAGE" --out /tmp/fuse-abi-browser
```

Browser runner uses Playwright/Chromium and HTTP cache disabled. No rootfs
sidecar is needed because its query explicitly sets imageCache=off.

## Actual Native result

Integrated Engine at `96ac3ef6` (FUSE readiness/clone change `ca279c30`
from the FUSE implementation branch and fsync correction `770015df`).
Tested on the copied CLI directory, so during later integrated builds the
executable under test was stable. Actual module hashes:

- Fiberish.Core.dll:
  `d716d3dd0767d4f3bc5bba99566db8ec1c4c168892931404dff2be4b0bc72de8`
- Podish.Cli.dll:
  `2531079c0a591819807370dae398ee21bae535137096a357e66d87bb112dca93`

Prepared single-layer ABI-v2 TAR hash
`3a59780e5be994346fbf3a5a4d2066765042b98f5fc7b41f4a69fc6c068cdec3`,
12,646,400 bytes.

All seven Native gates passed:

| Gate | Real observation | Wall seconds |
|---|---|---:|
| poll | blocked wake, 2 requests, unmount error readiness | 0.471 |
| epoll | blocked wake, 2 requests, unmount error readiness | 0.446 |
| EPOLLET | no duplicate initial event, blocked wake, 2 requests | 0.458 |
| EPOLLONESHOT | disabled until rearm, blocking wake, 2 requests | 0.453 |
| clone | original closed, cloned device servicing requests | 0.435 |
| libfuse3 MT shared fd | protocol 7.31, tids=4 peak=4 reads=4 | 0.525 |
| libfuse3 MT clone_fd | protocol 7.31, tids=4 peak=4 reads=4, no fallback | 0.534 |

The TID and peak values prove actual simultaneous guest callbacks, not
merely four host processes or an untested thread-pool configuration.
Here the guest scheduler uses one vCPU; concurrent callbacks can overlap via
cooperative guest syscalls, not necessarily execute physically in parallel.
The tests only qualify these portions of Linux FUSE ABI. They do not establish
all libfuse modes, ioctl forwarding, kernel passthrough, Android FUSE,
permissions or all Linux inode semantics.

Raw trial data (owned synthetic image/CLI/probes/logs):
`/private/tmp/podish-fuse-abi.qp9IfL/`; the final Native logs and
results.json are in `native-expanded/`.

## Actual Browser result

Same ABI-v2 image on the real headless Chromium 158.0.8127.108 ARM64 WASM
publish at
`/private/tmp/podish-storage-fuse-stress.fCb7D9/browser-fuse-mapped/wwwroot`
(includes FUSE device readiness/clone, expanded lifecycle and generic
asynchronous mapped read integration; no change to the test daemon).
Published wasm hashes:

- dotnet.native.a03ca5290z.wasm:
  `3a78881b84cbbb5330bd7aacad7eab324937bc7759cbf9ea1599d46f9241eb17`
- Fiberish.Core.g02t256f1y.wasm:
  `90bad94995ef8e809028f2a9276162b910c305188b92f9edc6a5a6a9409cb598`

Every phase started a new worker, used a unique OPFS data volume ID, and
required the authoritative guest exit packet. Results: **seven of seven
PASS**, including actual overlapping callbacks through cloned descriptors.

| Gate | Real observation | Wall seconds (worker startup included) |
|---|---|---:|
| poll | blocked wake, 2 requests, unmount error readiness | 1.499 |
| epoll | blocked wake, 2 requests, unmount error readiness | 1.487 |
| EPOLLET | no duplicate initial event, blocked wake, 2 requests | 1.497 |
| EPOLLONESHOT | disabled until rearm, blocked wake, 2 requests | 1.578 |
| clone | original closed, cloned descriptor still serving, 2 requests | 1.523 |
| libfuse3 MT shared fd | protocol 7.31, tids=4 peak=4 reads=4 | 1.988 |
| libfuse3 MT clone_fd | protocol 7.31, tids=4 peak=4 reads=4, no fallback | 2.022 |

Raw console/guest outputs and results.json:
`/private/tmp/podish-fuse-abi.qp9IfL/browser-expanded/`.
These are correctness/ABI gates including intentional sleeps, not a FUSE
throughput benchmark. They specifically exercise device poll/epoll
readiness; they are not a test of FUSE_POLL forwarding on mounted files.
No Android run was performed.
