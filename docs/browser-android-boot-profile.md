# Android 13 browser software boot: scheduler and service profiling

The 2026-12-11 grouped-JIT and shared Worker control follow-up is documented in
[Browser AArch64 grouped JIT and shared host control](browser-android-jit-worker.md).

This is a diagnostic follow-up to [the blocking I/O fix](browser-blocking-io.md). See the [bounded final boot follow-up](browser-android-final-boot.md) for real property completion after the 540-second reference window.
It does **not** equate a Wayland frame or boot animation with a booted Android
system. Completion requires an actual guest `getprop sys.boot_completed`
result of `1` and a visible Launcher3 frame.

## Reproduction and scope

* Base: `e855c179`, ARM64 guest, CoreCLR R2R WebAssembly, 1.5m baking;
  CMake reports `FIBERCPU_ENABLE_AARCH64_WASM_JIT=ON`, IA-32 disabled.
* Fresh temporary guest, 1536 MiB guest budget, software profile,
  540×320 landscape, 120 dpi, 30 fps, one guest virtual CPU,
  `JitMode=exact`, `BlockCacheSize=8m`.
* Same existing public ReDroid 13 ARM64 prepared `lean.json`
  (six layers, including real Android and pre-existing compatibility/boot
  overlays). SHA-256 of metadata:
  `32d898df2aa354843e577b2b787e042f7468dbb886ca3e15ac3d540db788470d`.
  The original Android layer digest is
  `sha256:ea535815ad56e91ee068cebedbeb1d9c5b2d8df5e831f05229083190e717d9da`.
  The existing boot-progress shell script reads `/proc/uptime`,
  `getprop sys.boot_completed`, and `pidof`. Neither image layers nor
  boot properties, services, or launcher output were modified for these runs.
* macOS arm64 (Mac17,6, 64 GiB), Chrome 158.0.8127.108; localhost range
  server and cold fresh Chromium profile for each run. OS filesystem cache
  is not purged. The baseline and final comparison windows are each 540 s. The
  intentionally poor FIFO and hot-threshold screening runs were stopped
  after their 120 s and 320 s samples respectively.
* No native Vulkan, ANGLE/WebGPU, touch/input, or host graphics changes.

For a trusted prepared image exported with `image.json`, `indexes/`,
and `blobs/`, publish a **local diagnostic build**:

```sh
dotnet publish Podish.Browser -c Release -p:FiberGuestI386=false \
    -p:FibercpuBakingPreset=1.5m -p:WasmBlockJit=ON \
    -p:PodishBootProfile=true -o /tmp/podish-boot-profile
mkdir -p /tmp/podish-boot-profile/wwwroot/android-lite
cp /path/to/lean.json /tmp/podish-boot-profile/wwwroot/android-lite/image.json
ln -s /path/to/indexes /tmp/podish-boot-profile/wwwroot/android-lite/indexes
ln -s /path/to/blobs /tmp/podish-boot-profile/wwwroot/android-lite/blobs
python3 scripts/serve_browserwasm.py --dir /tmp/podish-boot-profile/wwwroot --port 18960
# Separate terminal: install Playwright and psutil in your test environment.
python3 tests/android/browser-android-boot-observe.py \
    --url http://127.0.0.1:18960 --image /android-lite/image.json \
    --out /tmp/boot-observation --profile-host --timeout 540 --after-frame 540 \
    > /tmp/boot-observation.log 2>&1
```

To reproduce the baseline instrumentation as actually run, apply diagnostic
commit `572f3287` onto a clean worktree at `e855c179`, **without**
`9577bc79`. The FIFO experiment includes `9577bc79` and extended
service diagnostics `2d553104`. The latter adds snapshots at the same
20-second boundary and does not alter guest scheduling/Binder semantics.

### What is measured

* Scheduler owner-thread wall time inside `RunSlice` (includes guest
  interpreter, generated Wasm execution, native decoding, synchronous fault
  and syscall work, and JIT compilation); exact wall time inside
  `WaitForEvent`; residual time outside both. The top process times are
  split by PID and current `Comm`; use PID to aggregate because existing
  PR_SET_NAME handling lets a thread change the process label.
* Guest allocation and VFS page-cache counters against the configured
  guest memory quota, sampled independently of Chrome's process RSS.
  No full VMA/page-table scan is performed for each sample.
* Chromium renderer and descendant CPU time/RSS every 20 seconds from
  psutil. RSS is a sum, not PSS and not a guest budget; overlapping shared
  mappings can be counted multiple times. Completed HTTP blob ranges,
  requested range bytes and aggregate request response time (not exclusive
  stall wall time) are measured separately.
* In the test harness only, intercept synchronous `new WebAssembly.Module`
  calls in the worker and accumulate module count, input bytes, and
  synchronous JS module-construction wall time. This does not measure C++
  code generation, instance creation, or exact executed interpreter vs JIT
  instruction fractions; a module report is emitted only on the next
  compilation after the interval. Counts are not resident modules.
* Guest `/dev/kmsg` is forwarded in diagnostic builds and phase timestamps
  are from actual emitted Android log messages. The extended profile
  classifies Java services by executable path instead of mutable process
  name, samples task wait state and normalized syscall number, and reports
  Binder reply target PID/code/queue/looper metadata without IPC payload.
  These are snapshots, not cumulative times spent in each syscall.
* `PodishBootProfile` is a **build-time opt-in** (Browser in these measurements; subsequent EGL
  diagnostic also enables it on single-vCPU Native). Production
  logging, task dispatch and APIs are unchanged when it is absent. Do not
  enable kmsg forwarding on a public deployment with private user data.

## Findings before tuning

### Baseline (540 s)

| Observation | Actual time from host launch |
|---|---:|
| First delivered Wayland frame | 38 s |
| ART confirms guest Java JIT disabled (`-Xusejit:false`) | 23.9 s |
| Zygote finished verifying 4,417 mainline classes | 78.7 s |
| SystemServer entered (PID 333) | 161.8 s |
| SystemServer reading configuration | 369.4 s |
| ActivityManager memory class 256 | 395.1 s |
| Package parsing threads observed in profile | 501 s |
| Final observation | 540 s; boot animation only |
| Last observed `getprop sys.boot_completed` | empty at guest uptime 523.04 s |

The user-facing status was correctly only *First frame received*. Stop
did not acknowledge on this heavily loaded run; the existing UI forcibly
terminated the worker, reporting that temporary data was discarded.

The machine is not globally idle or HTTP blocked. From 60 s through the
deadline scheduler slice wall approaches 19.9 seconds in each 20-second
interval; idle is usually zero. At 80 s, HTTP reads had fallen to 5 range
requests/0.625 MiB/6 ms of response time per interval; at around 520 s they
were still low. Guest tracked allocation plus cached bytes at the last
sample was 348,942,336 bytes (333 MiB of 1.5 GiB), while Chrome renderer RSS
was much higher. Guest quota/reclaim is not the measured boot gate.

The baseline consumed chiefly SurfaceFlinger PID 81, bootanimation PID 259
and servicemanager PID 13 (for example 8.7 + 6.4 + 2.8 seconds out of 20
around T+140). SystemServer PID 333 spent only 0.1–0.4 seconds per 20-second
sample during much of the roughly 208-second gap between its entry and
reading configuration. The key remaining question is why the service thread
is waiting and why these other processes consume almost every owner slice;
it is not accurate to attribute that entire gap to Java decoding,
tarfs, JIT compilation, or global scheduler sleep.

The observed ART option `-Xusejit:false` is a property of this prepared
image, not the emulator JIT setting. The host still compiles AArch64 Wasm
blocks. A large early burst of 18,402 synchronous modules at 20 s took
284 ms in JS module construction; by 517.9 s only 18,804 had been seen.
Most new Android processes were effectively denied JIT slots.

### AArch64 Wasm JIT starvation: proven correctness defect

The ARM table is bounded to 1,024 live entries **globally**, but its old
victim selection only considered the requesting arena. When early
long-lived address spaces held every slot, a later process had no own
victim to evict and its hot block could never install. This isn't a
guest ART choice. A deterministic two-address-space Wasm fixture fills
the table with 1,024 live blocks, then requires a different compiled
block from another address space. The unmodified runtime fails at the
second arena's compile assertion, and the corrected runtime passes:
the previous block returns to its own threaded entry and retains its
own rearm threshold; distinct guest ADD instructions remain correct;
destruction of either arena cannot release the other's transferred slot.

`9577bc79` experiments with global FIFO victim selection, moving slot
ownership only after successful compilation/installation. IA-32's
unscoped table eviction is unchanged. Bounded CTest execution:
`aarch64_wasm_jit` fails before and passes after including previous
instruction, fault, SMC/invalidation, and eviction cases.

However, **this correctness slice alone is not a deployable Android
performance change**. Under the exact same Android settings, the early
profile exposes severe compilation churn:

| At 20 / 40 / 120 s | Baseline | Global FIFO |
|---|---:|---:|
| Module count at 20 s | 18,402 | 233,476 |
| Module count near 40 s | no new report | 502,975 |
| Module count near 120 s | 18,490 (T+121.8) | 1,587,657 |
| JS synchronous module construction near 120 s | 285 ms | 25,804 ms |
| First Wayland frame | 38 s | 72 s |

The FIFO screening was intentionally interrupted after its 120-second
profile; Chromium was torn down by the test context, not a verified GUI
Stop. No boot completion is claimed. While restoring JIT access, 1,024
slots plus the existing default Wasm hot threshold of 8 trigger excessive
recompilation. We should not merge global FIFO as an unqualified startup
optimization.

### Raising the Android hot threshold did not solve the regression

A separate diagnostic publish added only `JitHotThreshold=128` to the
existing `spec/android/device-v1.json` Browser CPU options on top of
the FIFO candidate. This was a temporary, reproducible trial, not
a shipped contract change. It reduced churn versus FIFO at threshold
8 (236,147 modules / 3.65 s construction by 40 s, rather than 502,975 /
8.78 s), but still regressed against the original runtime.

| Stage | Original 10M slice | FIFO + hot threshold 128 |
|---|---:|---:|
| First actual frame | 38 s | 50 s |
| Verified 4,417 mainline classes | 78.7 s | 120.8 s |
| SystemServer entered | 161.8 s | 210.8 s |
| Reading configuration | 369.4 s | Not reached in 320 s |

The hot128 run was intentionally stopped after its 320 s sample; module
creation had reached 1,628,448 / 22.0 s synchronous construction. No guest
boot completion was observed. The recorded screenshot is the Android
boot animation. Both the FIFO runtime change and temporary device
contract option were removed, leaving the original 8 MiB code cache
and original JIT behavior for the next scheduler trial. The historical
fixture and failed performance comparison are retained for review.

The important new observation: in the hot128 diagnostic, actual
SystemServer PID/TID 303 (not just the mutable `Comm` label) was
`Ready/RunningGuest` at T+220, 240, 260, 280 and 300 seconds, with
different PCs. Its other threads were often blocked normally on
futex, nanosleep, read or Binder ioctl; the Binder looper was
waiting for incoming work with an empty queue/private queue,
not blocked on an outgoing synchronous Binder reply. The main
thread's samples and only about 0.1–0.4 s of process slice time
per 20-second interval are inconsistent with a single permanent
Binder deadlock at those observations. The scheduler is mostly
busy running SurfaceFlinger, bootanimation and servicemanager.

### Testing browser scheduling latency

The single browser owner thread executes both guest instructions and
timer/HTTP/continuation work. The normal slice allows 10,000,000
instructions, even when another task is already due or ready. The
new real ARM64 Linux fixture creates two runnable CPU-bound children
(no yield/sleep or host callbacks in their loops); its parent performs
12 real 20 ms nanosleeps, checks no early return, and terminates/waits
for both peers. This is a scheduler latency test, not a boot substitute.

With identical guest executable, legacy Browser worker and host, the
10M scheduler produced 67.981 ms mean / 77.500 ms maximum sleep;
the 1M instruction browser slice produced 24.791 ms mean / 25.785 ms
maximum. Both returned success and exited 0. The non-profile Release
build repeated the 1M fixture (24.510 ms mean / 25.410 ms max, exit 0).
Native, IA-32 Browser and existing interactive/foreground slice policies
are unchanged.

Reproduce with the same baseline and 1M builds:

```sh
mkdir -p /tmp/podish-latency/root/bin
zig cc -target aarch64-linux-musl -static -O2     tests/android/browser-scheduler-latency-probe.c -o /tmp/podish-latency/root/bin/sh
tar -C /tmp/podish-latency/root -cf /tmp/podish-latency/rootfs.tar bin
python3 tests/android/browser-blocking-io.py --url http://127.0.0.1:18960     --tar /tmp/podish-latency/rootfs.tar --out /tmp/latency-evidence     --expected 'PASS scheduler latency probe' --timeout 60
```

The opt-in profiler also reports dispatch count, summed/max slice wall,
and summed/max time between ready-queue enqueue and starting the
corresponding slice. Summed ready time may exceed interval wall because
several tasks can simultaneously be queued; it is not idle or CPU wall.

### 1M-slice real Android comparison (same 540-second window)

This trial restores the original JIT slot policy and device CPU options;
the only production behavior change is the AArch64 Browser-only ordinary
instruction limit (10M → 1M), with the original 250K interactive and
1M foreground-grace limits preserved. The extra profiler adds bounded
accounting and snapshots but does not change the guest image.

| Actual stage | Original 10M | Browser 1M |
|---|---:|---:|
| First delivered frame | 38 s | 34 s |
| Zygote verified 4,417 classes | 78.7 s | 59.8 s |
| SystemServer entered | 161.8 s | 90.4 s |
| Reading configuration | 369.4 s | 185.6 s |
| ActivityManager memory class 256 | 395.1 s | 198.2 s |
| Package parsing threads in profile | 501 s | 260 s |
| SystemServer SecondaryZygotePreload | Not reached | 356.6 s |
| SystemServer Making services ready | Not reached | 513.4 s |
| ActivityManager starts real SystemUI / PermissionController | Not reached | 523.3 s / 523.4 s |
| `sys.boot_completed=1`, Launcher3 | Not observed | Not observed |

The 208-second SystemServer entry-to-configuration interval is reduced
to 95 seconds, and the later service milestones are real guest logs.
This is approximately twice the boot-stage speed, **not** a 2× frame
rate or a completed Android startup. At the actual 540 s deadline,
SystemUI and PermissionController processes had started (PIDs 645 and
650) but the real canvas still showed the Android boot logo. The last
guest property reading was empty at uptime 523.67 s. No touch or
Launcher acceptance was attempted. As on the baseline, the Stop
control eventually forced worker termination rather than receiving
a cooperative stop acknowledgment at high load.

The new dispatch measures give a concrete explanation for the long
early SystemServer interval. PID 262 at T+100 s executed 1,108 slices
in 284 ms of slice wall, with **15,348 ms summed ready-queue delay**
(maximum 44.0 ms). At T+140 it executed 1,232 slices in 205 ms but
accumulated 16,114 ms ready delay. Its frequent short syscall/file
page/continuation slices yield behind CPU-heavy tasks. This is not
time spent blocked on tarfs or an outgoing Binder reply. A shorter
instruction budget improves wake latency while keeping original
runtime semantics; remaining high ready time motivates a later
time-fair or adaptive scheduling policy, not a fake guest yield.

Late phases also contain normal Binder reply waits (e.g. T+220
target PID 13/service manager, transaction code 1, two incoming
messages, one looper; T+360 code 2, one incoming message, one
looper). They progress to subsequent services; no permanent Binder
deadlock is established. Actual ActivityManager also repeatedly
reports absence of the lmkd socket from T+338.6. The prepared
stock-derived image doesn't exhibit the repository's patched
framework retry suppression. This is a remaining service/compatibility
issue to investigate against real Android, not a reason to inject a
fake lmkd or set a boot marker.

At T+540, guest allocated + cached bytes are 454,512,640 (433 MiB of
1.5 GiB); the higher value than baseline reflects more booted services.
At T+522, only 16 HTTP blob ranges, 3.5 MiB requested, 37.4 ms aggregate
response time per interval were observed, despite near-continuous
guest slices. There were 18,757 synchronous Wasm modules / 301 ms
construction by T+509, comparable to the baseline. Thus the improved
stage progression did not require increasing memory, changing ART
JIT settings, changing the image, or increasing host JIT compilation.

The baseline run included brief local CTest compilation/linking late
in its window; the previously recorded independent diagnostic
observation in [the blocking I/O report](browser-blocking-io.md) also
placed configuration reading around 368 s. The real image comparisons
are individual runs (not statistical benchmark averages), with the
same fixed budgets and timestamps and an independently reproducible
timer-latency fixture. No further unbounded boot observations were
performed.

### Regression checks

A normal (no boot-profile build switch) Browser Release publish
passed the unchanged real blocking HWC fixture in both screen
orientations with exact expected SHM pixels. Device create,
validation, save/reload/export, responsive layout, missing-image
failure, Stop/cancel, true zero guest exit, import/remove, and
the legacy Android software entry all passed. A separate legacy
Linux import ran the original real blocking poll/read, epoll,
poll timeout and nanosleep fixture and exited 0. The production
1M latency fixture also passed without profile instrumentation.
The native dual-guest scheduler, urgent ingress, async syscall, wait,
Binder, and device configuration filter passed 87 tests (0 failed).
All four AArch64 Wasm CTests also passed during FIFO investigation.
These are smoke/regression tests, not a claim that full Android
has completed.

## Evidence

See [baseline timeline](browser-android-boot-profile-evidence/baseline-timeline.txt),
[baseline raw console](browser-android-boot-profile-evidence/baseline-console.log.gz),
[FIFO timeline](browser-android-boot-profile-evidence/fifo-timeline.txt),
[FIFO raw console](browser-android-boot-profile-evidence/fifo-console.log.gz),
[1M timeline](browser-android-boot-profile-evidence/slice1m-timeline.txt),
[1M raw console](browser-android-boot-profile-evidence/slice1m-console.log.gz),
[1M final screenshot](browser-android-boot-profile-evidence/slice1m-final.png),
[hot128 timeline](browser-android-boot-profile-evidence/hot128-timeline.txt),
[hot128 raw console](browser-android-boot-profile-evidence/hot128-console.log.gz),
[latency 10M](browser-android-boot-profile-evidence/latency-10m.txt) /
[latency 1M](browser-android-boot-profile-evidence/latency-1m.txt), and [production UI smoke](browser-android-boot-profile-evidence/production-ui.txt),
[production blocking I/O](browser-android-boot-profile-evidence/production-blocking-io.txt),
[production latency](browser-android-boot-profile-evidence/production-latency.txt),
[native regression](browser-android-boot-profile-evidence/native-regression.txt), and [fixture before](browser-android-boot-profile-evidence/jit-regression-before.txt) /
[after](browser-android-boot-profile-evidence/jit-regression-after.txt).
Raw logs are compressed, not rewritten; timeline files select original
events. The Node test's generated minified JS exception line is omitted
from the text excerpt only. See the real baseline and FIFO canvas PNGs
in that directory; the baseline logo is not Launcher3; the FIFO canvas was still black at
102 seconds.
