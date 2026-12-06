# Browser blocking guest I/O wakeup

Baseline `22244bb5` (Android GUI merged, trim-safe profile validation).
This is a generic async syscall completion fix, not a Wayland polling
workaround. Native/Browser use the same guest I/O implementation.

## Minimal reproduction and root cause

The original [GUI slice](android-device-ui-verification.md) stopped at
Wayland `wl_display.sync`: the server accepted the connection, sent the
registry globals plus callback, but a normal blocking client never
continued to bind globals. The test-only nonblocking receive/yield
workaround was only evidence for the display transport.

The new static ARM64 [guest probe](../tests/android/browser-blocking-io-probe.c)
isolates the same failure without Android, graphics or HTTP rootfs
streaming. It creates an AF_UNIX socketpair, starts an ordinary guest
thread that writes a byte after 50 ms, and waits using **blocking** poll,
read and epoll. The writer remains runnable until its delayed write so
it does not depend on a second blocking syscall to trigger the read.
The probe also checks empty poll timeout, nanosleep and elapsed wait
times, and requires the payload and successful process exit.

On the actual CoreCLR Wasm R2R Worker, baseline poll and read both
printed `peer wrote` then stalled. Native on the same static binary
passed all five cases. A separate nanosleep-only Wasm baseline passed,
so it was not a general scheduler timer or Unix socket readiness failure.

Temporary trace on the baseline (not shipped) observed syscall 414
(the translated ppoll_time64 handler) registering its observer with
`KernelSyncContext` installed. After the peer wrote, the scheduler was
idle with the **pending ValueTask already completed** but guest task
still `Waiting`; the final observer callback did not run:

```text
log [io-trace] observe tid=1 syscall=414 sync=KernelSyncContext
log [io-trace] idle tid=1 syscall=414 completed=True status=Waiting
log [io-trace] idle tid=1 syscall=414 completed=True status=Waiting
log [io-trace] idle tid=1 syscall=414 completed=True status=Waiting
log [io-trace] idle tid=1 syscall=414 completed=True status=Waiting
```

`6af337ea` replaced the previous async wrapper with a common final
ValueTask observer. Both the narrow and wide observers used
`ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted`. For a
Task-backed ValueTask completing under a scheduler SynchronizationContext,
the unconstrained continuation may be queued to the CLR ThreadPool
instead of running inline. Native has an independent host thread pool
that can enqueue `CompleteAsyncSyscall` to the kernel scheduler even
when its owner is waiting. In Browser's single-threaded CoreCLR worker,
the kernel scheduler remains in a synchronous call and waits on
SAB/Atomics for guest events. A continuation queued to the CLR
ThreadPool cannot run until control returns to the worker event loop,
which will not happen while the guest waits for this very completion.
Inlineable simple wait sources can succeed even on the baseline.

## Fix

- `FiberTask.HandleAsyncSyscall` opts into capturing the kernel
  synchronization context only on Browser, for **both** int and long
  ValueTask observers. Native keeps its context-free path.
- Use the scheduler-wide context, not the per-task one. Scheduler
  `DispatchSyncContextPost` intentionally drops retiring task-context
  work; the final observer must still consume the result of a late
  ValueTaskSource after retirement. Scheduler-wide Post delivers the
  callback, which uses the existing generation-checked completion
  ingress and does not resume a retired task. Restore the original
  context immediately after observation registration.
- No change to socket readiness, timers, poll timeouts, guest HWC,
  guest CPU/JIT, host graphics backend, or the scheduler's wait strategy.

The native tests cover an asynchronous Task-backed completion posting
to the scheduler, captured ValueTaskSource completion after retirement,
and full-width results with both observation policies. The existing
generation and ptrace/retirement tests remain unchanged.

## Reproduction

Use the pinned .NET 12 SDK/workload, Zig and Playwright/Chromium.
From the repository root:

```sh
mkdir -p /tmp/podish-blocking-io/root/bin
zig cc -target aarch64-linux-musl -static -O2 -pthread \
    tests/android/browser-blocking-io-probe.c \
    -o /tmp/podish-blocking-io/root/bin/sh
tar -C /tmp/podish-blocking-io/root -cf /tmp/podish-blocking-io/rootfs.tar bin

dotnet build Podish.Cli -c Release -p:FiberGuestI386=false \
    -p:FibercpuBakingPreset=1.5m -p:AArch64Jit=ON
cli="$PWD/Podish.Cli/bin/1.5m/Release/net12.0/Podish.Cli.dll"
(cd /tmp/podish-blocking-io && dotnet "$cli" run --rm \
    --rootfs /tmp/podish-blocking-io/root -- /bin/sh)

dotnet publish Podish.Browser -c Release -p:FiberGuestI386=false \
    -p:FibercpuBakingPreset=1.5m -p:WasmBlockJit=ON \
    -o /tmp/podish-blocking-web
python3 scripts/serve_browserwasm.py --dir /tmp/podish-blocking-web/wwwroot
# Another terminal:
python3 tests/android/browser-blocking-io.py --url http://127.0.0.1:8081 \
    --tar /tmp/podish-blocking-io/rootfs.tar --out /tmp/blocking-evidence
```

Build the same C fixture with `-DPROBE_ONLY_READ` or `-DPROBE_ONLY_SLEEP`
(and create a distinct tar) to isolate baseline behavior. Native
regression tests use a **dual-guest** build because existing tests
construct i386 engines in addition to AArch64 engines:

```sh
dotnet test Fiberish.Tests -c Release -p:FiberGuestI386=true \
    -p:FibercpuBakingPreset=1.5m -p:AArch64Jit=ON \
    --filter 'FullyQualifiedName~FiberTaskAsyncSyscallTests|FullyQualifiedName~WaitSyscallTests|FullyQualifiedName~SocketSyscallTests|FullyQualifiedName~VFS.NetworkTests'
```

For Wayland, follow [the GUI smoke instructions](android-device-ui-verification.md#reproduce-acceptance-without-android-user-data)
with the default `blocking` fixture. It builds the original
`android/hwc/wayland.c`, including its real poll, blocking reads and
reader pthread, unchanged. Do not use `nonblocking` for the fixed-path test.

## Verified results (macOS arm64 / Chrome 158 / CoreCLR R2R Wasm)

| Test | Baseline | Fixed |
|---|---|---|
| Native full guest I/O probe | PASS | PASS; same binary, native observer path unchanged |
| Wasm socketpair poll/read | Timeout despite peer write | PASS |
| Wasm epoll, poll timeout, nanosleep | Nanosleep-only PASS; full probe stalls at poll | All PASS; process exit 0 |
| Native scheduler, async syscall observer, socket/wait/network tests | — | 160 passed, 0 failed (dual guest build) |
| Browser original blocking HWC, 320×540 and 540×320 | Handshake stalled | Exact guest RGB samples both orientations |
| Browser product create/save/reload/import/remove, missing image, Stop/cancel/exit | Prior nonblocking fixture | Full UI smoke PASS with blocking fixture, actual zero guest exit; Stop acknowledged with code 1 on forced stop |
| Legacy Browser Android / Linux paths | Blocking Android stall | Original route renders blocking fixture; legacy Linux import runs full blocking probe |

The ARM64-only xUnit build crashed when older tests attempted to create
i386 engines; the dual-guest rerun passed. This is not a green result
for the entire repository test suite.

### Actual Android 13 observation

Using the previously prepared public ReDroid 13 ARM64 `lean.json`
fixture (real Android userspace and existing compatibility/boot overlays,
not the synthetic `/init` fixture), default 1.5 GiB, 540×320, 120 dpi,
30 fps, software rendering:

- T+2 s: actual session started.
- T+34 s: actual first SHM frame; black initial screen.
- T+64 s: visible Android boot animation; subsequent screenshots show
  animation changes. At T+214 s the display still showed animation,
  not Launcher3. Stop terminated the temporary worker after no guest
  Stop acknowledgement.

Two further bounded cold boots were observed independently of the
synthetic fixture:

| Prepared Android image | Observation |
|---|---|
| Same two-layer stock/compatibility `image.json` used for the original 12-minute failing product trial | Session T+2 s; no first frame by T+720 s, even though runtime continued executing guest work. Forced Stop acknowledged with code 1. This image remains unqualified. |
| Same six-layer `lean.json`, diagnostic build forwarding guest kmsg at warning level so the existing boot-progress overlay is visible | First frame again T+34 s; Android 13 fingerprint, SurfaceFlinger HAL display/hotplug and bootanim start in guest log; Zygote forked child PID 278; actual SystemServer log “Entered the Android system server!” around T+157 s, “Reading configuration...” around T+368 s, ActivityManager logged memory class 256 around T+392 s. At last progress poll (guest uptime 497.47 s) `boot_completed=` was still empty and `pidof system_server` had not found that name. The T+514 s screenshot still shows the Android animation, with Stop falling back to worker termination. No Launcher3 or successful boot property observed. |

The diagnostic build temporarily changed only the log threshold and level
in `GuestKmsgInode.WriteFromHost` from Information to Warning. No guest
data, image metadata, I/O control flow, runtime state or graphics path was
changed; that local instrumentation was restored, not committed. The
earlier production-level build independently reproduced the first frame.
The diagnostic logs show slow ART verification, Zygote fork and system
server startup continuing, rather than identifying another proven
blocking I/O deadlock. These are observations, not a root-cause claim
for the remaining Android startup delay.

Do not describe this as complete Android boot or gameplay. Launcher
and touch have separate acceptance gates. The committed Browser software
UI is display-only. The user's pending input work in the main worktree
touches `EvdevInode`, `VirtualConsoleInput`, Browser exports/interop,
legacy App and CLI Wayland input; the scheduler fix does not overlap
those files or modify them. The main worktree still has its original
21 dirty paths; the intersection with this branch's changed paths is
empty. Because Launcher never appeared and host touch is not wired in
this committed path, a real Android input acceptance test could not be
performed.

### Evidence

- [Native baseline terminal output](browser-blocking-io-evidence/baseline-native.txt),
  [fixed Native terminal output](browser-blocking-io-evidence/fixed-native.txt)
- [Wasm baseline poll](browser-blocking-io-evidence/baseline-wasm-poll.txt),
  [read](browser-blocking-io-evidence/baseline-wasm-read.txt),
  [nanosleep](browser-blocking-io-evidence/baseline-wasm-sleep.txt),
  [observer trace](browser-blocking-io-evidence/baseline-observer-trace.txt)
- [Fixed Wasm terminal output](browser-blocking-io-evidence/fixed-wasm.txt),
  [native test output](browser-blocking-io-evidence/native-tests.txt)
- [Fixed blocking HWC UI smoke log](browser-blocking-io-evidence/fixed-blocking-wayland.txt),
  [landscape](browser-blocking-io-evidence/landscape-frame.png),
  [portrait](browser-blocking-io-evidence/portrait-frame.png)
- [Actual ReDroid first frame](browser-blocking-io-evidence/redroid-first-frame.png),
  [actual Android boot animation](browser-blocking-io-evidence/redroid-boot-animation.png),
  [observed milestones](browser-blocking-io-evidence/redroid-lean-observation.txt)
- Two actual animation captures [T+64 s](browser-blocking-io-evidence/redroid-animation-0064.png)
  and [T+94 s](browser-blocking-io-evidence/redroid-animation-0094.png)
- [Stock 12-minute observation](browser-blocking-io-evidence/redroid-stock-observation.txt),
  [final stock screenshot](browser-blocking-io-evidence/redroid-stock-timeout.png)
- [Extended guest-kmsg observation](browser-blocking-io-evidence/redroid-diagnostic-observation.txt),
  [T+514 s animation screenshot](browser-blocking-io-evidence/redroid-diagnostic-final.png)

Original unfiltered build, HTTP, guest and trace logs/screenshots are in
`/tmp/podish-io-wake/` on the test host. The milestone and observer
files contain actual selected lines (not generated fixture output);
terminal transcripts normalize line endings and trailing screen padding.
