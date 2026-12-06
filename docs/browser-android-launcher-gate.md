# Browser Android 13: real software fence and Launcher readiness investigation

Follow-up from `5f32730a` and the [900-second observation](browser-android-final-boot.md).
The goal remains **both actual guest boot completion and a visible Launcher3**.
A successful first Wayland frame, a Binder transaction, or an Activity start
does not establish the second milestone.

## LMKD framework build boundary

The existing pinned [source patch](../android/patches/frameworks/base/0003-skip-unavailable-lmkd-on-podish.patch)
returns failure immediately for LMKD writes when `ro.boot.podish=1` and
suppresses reconnects. It was already checked against pinned AOSP r83 in
the previous investigation. The full source and ReDroid build procedure is
in [android/README.md](../android/README.md); a new smaller source-only
`m services` path produces a dex-inclusive JAR and overlay. The separate
prepared-image appender uses the existing tarfs index generator and keeps
the original image intact. The packaging fixture checks whiteout entries,
layer order, the new image identity, unchanged base files and refusal to
overwrite the prior store.

[Local preflight](browser-android-launcher-gate-evidence/framework-build-preflight.txt)
found no suitable synced AOSP source tree, Soong installation, or
source-built framework. This is an ARM64 macOS host; the existing stopped
Podman VM has only 2 GiB/100 GiB and is not an x86-64 Android build host.
All six discovered rootfs services.jar copies have the same stock hash.
An earlier binary ODEX modification experiment was discovered and
explicitly **not used**. No stock file, boot marker, daemon, socket or
binary was modified. The helper itself exited at its platform guard;
the actual framework build, overlay boot compatibility and measured
3-second retry removal remain unvalidated. A real pinned source build on
a suitable builder is still required; a packaging-only test is not evidence
of an Android framework build.

## Where the software fence actually waits

The added opt-in `PodishBootProfile` instrumentation records actual timed
blocking futex returns for SurfaceFlinger, bootanimation and composer
services, plus timed-out polls including the initial descriptor types.
Service snapshots also identify mapped guest files rather than only
anonymous VMA labels. There is no change to waits, timer expiry, delivery,
scheduling, graphics transport, or application code.

The pinned AOSP r83
[GLESRenderEngine.cpp](https://android.googlesource.com/platform/frameworks/native/+/refs/tags/android-13.0.0_r83/libs/renderengine/gl/GLESRenderEngine.cpp)
has two different synchronization paths. Its native-fence flush can
return an invalid FD if native fence synchronization is unavailable;
in that case it uses an EGL fence finish path. The latter calls
`eglClientWaitSyncKHR` with a literal two-second timeout, reports
timeout and returns failure; the draw path reports a flush failure
instead of successful composition. The observed guest software renderer
identifies as ANGLE 2.1.1 (b93a9f24aa3f), Vulkan SwiftShader, **not host GL**.

In the new real stock-derived Browser run, the first two guest warnings
correlate directly with the following actual syscall completions:

| Host time | Process/thread | Requested / measured wait | Actual return | Guest message |
|---|---|---|---|---|
| 32.902 s | SurfaceFlinger 82/82 | 1996 / 1997.0 ms | private WAIT_BITSET, -ETIMEDOUT (-110) | 32.918 s fence timeout + flush failure |
| 44.837 s | SurfaceFlinger 82/82 | 2000 / 2001.8 ms | private WAIT_BITSET, -ETIMEDOUT (-110) | 44.907 s fence timeout + flush failure |

Both sampled PCs are in the stock bionic libc futex code. No composer
FD poll timeout is reported in these windows. A genuine first 540×320
Wayland SHM frame follows at 32.968 s, and actual HWC frame counters
continue increasing (frame 600 at 227.156 s). This localizes the
observed deadline to guest-internal EGL/CPU synchronization, not a
three-second HWC acquire-FD poll or a delayed emulated wait timer.
It does not determine whether the SwiftShader producer was still
executing, waiting on another dependency, or failed to wake the
condition variable. Do not fabricate a signaled fence or lengthen
timeouts globally. The source was retrieved from the pinned AOSP tag
and inspected, not compiled into the stock-derived guest.

After boot completion, the same real main thread had four additional
timeouts at T+714.665, +719.177, +740.529 and +798.686, with measured
waits within 5 ms of the guest-requested timeout. The next guest
RenderEngine warning followed each. At T+721.568, it also returned
**success (0) from a 1,993.7 ms wait with a 2,000 ms deadline** on the
same private futex address as the first and last timeout. Thus a
systematically broken private-futex wake or missing HWC FD signal does
not explain every transaction. There were 18 timed-out graphics
polls, but their observed descriptor was SurfaceFlinger TID 1107's
eventfd (progressively increasing timer durations up to 30 seconds),
not an HWC acquire fence. The timeout messages ceased after T+798.734
and subsequent actual Launcher drawing progressed. This is evidence
of an internal EGL deadline and a mixture of wake and timeout
outcomes; it does not isolate the producer's exact execution or prove
which guest work consumed the two seconds.

## One bounded 1,050-second observation

Same six-layer lean metadata SHA-256
`32d898df2aa354843e577b2b787e042f7468dbb886ca3e15ac3d540db788470d`,
same unmodified stock-derived image, software Wayland SHM,
540×320 at 120 dpi / 30 fps, 1536 MiB guest quota, one vCPU, AArch64
1.5m baking, exact Wasm JIT and original 8 MiB code cache.
Fresh headless Chrome on the same ARM64 macOS host. One observation
window was chosen before launch; no further full boot run or
extension was performed. The additional diagnostic logging is the
only runtime change. No new alternate renderer, LMKD workaround, source
patch, guest property, injected activity, bitmap or input was added.

| Genuine observed milestone | Previous 900 s run | New 1,050 s run |
|---|---:|---:|
| First Wayland frame | 34 s | 32.968 s (observer sample 34 s) |
| Entered SystemServer | 92.1 s | 89.729 s |
| SystemServer reading configuration | 189.5 s | 184.644 s |
| ActivityManager memory class | 202.2 s | 197.633 s |
| SecondaryZygotePreload | 362.7 s | 354.024 s |
| Making services ready | 524.5 s | 510.021 s |
| SystemUI startup | 536.0 s | 519.883 s |
| SurfaceFlinger confirms boot finished | 717.4 s | 701.123 s |
| Init's actual boot-completed property action | 722.8 s | 704.912 s |
| Actual guest getprop returns 1 | 749.6 s | **723.241 s** |
| Real HOME selects QuickstepLauncher | 770.0 s | 763.740 s |
| Launcher3 process started | 775.1 s | 770.642 s (PID 1555) |
| Visible Launcher content | Not observed | **Between 908 s and 938 s sample** |
| Actual Android Displayed Launcher3 log | Not observed | **Not observed** |

The UI at T+908 was still light gray. The actual T+938 canvas shows
the Launcher search widget and app icons; T+968 shows an additional
gallery icon; the final screenshot shows genuine Launcher content
inside the actual Browser display. The wallpaper is black and expected
system bars/labels are not fully rendered. The Launcher main thread
was alive and in its event loop. This is a **visual Launcher
milestone**, not complete graphics/input acceptance. Screenshot samples
are only every 30 seconds; 938 s is an upper bound for the first
observed visible content, not an instrumented draw timestamp.
No `Displayed com.android.launcher3/` guest log was observed, so
the strict observer returned failure (exit 1). Do not waive that
criterion or relabel the screenshot as full product readiness.
The UI still accurately labels the result "First frame received."

The 1,050-second deadline was respected; final explicit Stop discarded
temporary data with guest exit code 1, not an orderly guest shutdown.
No input test was conducted on this incomplete visual state.

## Launcher Binder receiver chain is now observable

The recorded transaction IDs prove these were **distinct, delivered
requests**, not one lost Binder message waiting permanently in the
driver. All the sampled synchronous replies below were for real
SystemServer PID 262 with receiver thread identified, no incoming
backlog, and the receiving task blocked on normalized
`futex_time64` (422); no nested outgoing Binder call was tracked.

| Sample | Launcher main transaction | Handle / code | Age | Receiver TID |
|---|---:|---|---:|---:|
| 780.795 s | 17012 | 1 / 19 | 7.958 s | 738 |
| 800.801 s | 17211 | 1 / 24 | 11.386 s | 1418 |
| 820.806 s | 17382 | 1 / 98 | 3.001 s | 452 |
| 860.824 s | 17827 | 1 / 13 | 12.829 s | 738 |
| 880.854 s | 18133 | 45 / 22 | 1.587 s | 743 |
| 900.849 s | 18428 | 1 / 13 | 1.095 s | 1021 |
| 940.878 s | 19415 | 1 / 98 | 0.491 s | 453 |

Another Launcher thread's tx 17207 at T+800.799 was already delivered
to TID 1023, waiting on futex, age 12.356 s. At T+840 the main
thread itself waited on futex, at T+920 it was runnable, and at
T+960 through the late samples it was in epoll (319). The two code-13
samples had different receiver TIDs and transaction IDs. Thus this
episode is actual receiver-side lock/condition waiting and repeated
service latency, not a permanently stuck incoming Binder queue or
one transaction. These metadata-only samples cannot identify the
interface or exact Java lock owner from the transaction code alone;
the diagnostic does not record parcel payloads, and the mutable
process label is not a dependable receiving-thread name.

The stock framework still reports **26,003** reconnect warnings
and 113 actual slow OOM adjustments of 3,001–3,085 ms, totaling
340.399 seconds (45.439 before, 294.960 after the first init
boot-completed action). Summed durations are not exclusive wall
time. The receiver waits occur during persistent LMKD failure,
e.g. the actual `SLOW OOM ADJ: 3001ms for pid 1555 = 0` at
T+796.415. This makes framework lock contention a plausible
contributor, **not** proof of the exact receiver futex owner or
that fixing LMKD alone fixes the remaining visual fidelity.
At T+1040 the scheduler spent 5.496 s running slices and 14.311 s
idle over the 20 s interval; tracked guest allocated+cache was
736,436,224 bytes of a 1,610,612,736-byte quota. At T+1045
29 HTTP ranges totaled 6,815,744 bytes and 23.2 ms summed response
time. Neither quota exhaustion nor persistent tarfs transfer
explains this late gate.

## Reproduction and retained evidence

Publish using the [previous profile recipe](browser-android-boot-profile.md)
from the diagnostic commit; serve the identical prepared base locally.
Run with **both** strict flags:

```sh
python3 tests/android/browser-android-boot-observe.py \\
  --url http://127.0.0.1:18967 --image /android-lite/image.json \\
  --out /tmp/launcher-gate/run --profile-host \\
  --timeout 1050 --after-frame 1050 \\
  --require-boot-completed --require-launcher-displayed \\
  > /tmp/launcher-gate/run.log 2>&1
```

Use `--chrome /path/to/Chrome` if the bundled Playwright Chromium
is unavailable. The diagnostic CoreCLR R2R Browser build succeeded.
The normal Native dual-guest build passed **66/66** filtered wait,
Binder and async-syscall tests; the real Browser blocking I/O
regression and LMKD capability probe both passed (guest exit 0).
The Python packaging test passed; the actual Linux framework compile
was blocked as described above.

* [Complete compressed original console](browser-android-launcher-gate-evidence/run-1050s-console.log.gz)
  and [selected timestamped lines](browser-android-launcher-gate-evidence/timeline.txt).
* [Blank 908 s canvas](browser-android-launcher-gate-evidence/canvas-908s.png),
  [actual visible 938 s canvas](browser-android-launcher-gate-evidence/canvas-938s.png),
  [968 s canvas](browser-android-launcher-gate-evidence/canvas-968s.png),
  [final 1,050 s full UI screenshot](browser-android-launcher-gate-evidence/final-1050s.png).
* [Framework build preflight](browser-android-launcher-gate-evidence/framework-build-preflight.txt),
  [Native regression](browser-android-launcher-gate-evidence/native-wait-tests.txt),
  [Browser blocking I/O](browser-android-launcher-gate-evidence/browser-blocking-io.txt),
  [Browser LMKD probe](browser-android-launcher-gate-evidence/browser-lmkd-capability.txt).

## Remaining work

Use an actual pinned external Linux build host for the framework
overlay and compare the same stock-derived control with fresh guest
data and a predeclared time window. Verify the absence of the
3-second waits using real guest logs, then measure Launcher display
timing and system-bar/wallpaper rendering. If EGL deadlines persist,
trace the actual SwiftShader producer/condition-variable wake and
worker execution, rather than simulating GL completion. If the
source-built JAR is incompatible with the stock classpath, test a
full pinned source image instead. Neither LMKD behavior nor the
guest EGL fence implementation was changed in this investigation.
