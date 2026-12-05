# Android 13 Browser: from SystemUI startup to actual boot completion

See the [subsequent 1,050-second visual Launcher milestone](browser-android-launcher-gate.md)
for the bounded follow-up and actual software fence/receiver diagnostics.

This follows the [1M-slice boot profile](browser-android-boot-profile.md)
on the merged baseline `e167eb44`. It uses the real lean ReDroid 13
software guest, not a synthetic Android init, injected service, forced
property, or substitute display.

## Exact comparison and outcome

* Same prepared six-layer `lean.json` metadata SHA-256
  `32d898df2aa354843e577b2b787e042f7468dbb886ca3e15ac3d540db788470d`.
  All original image blobs, overlays and boot/provisioning scripts
  were left unchanged.
* ARM64 Browser, 1.5m baked interpreter, exact host Wasm JIT, original
  8 MiB code cache, 1M ordinary instruction slice, one virtual CPU,
  1536 MiB guest budget, software Wayland SHM, 540×320, 120 dpi, 30 fps.
  macOS arm64, Chrome 158.0.8127.108, localhost range server, fresh guest.
* One **900-second** observation, not repeatedly extended. The earlier
  run ended at 540 s and had reached SystemUI process startup.

| Actual guest stage | Previous 540 s run | New 900 s run |
|---|---:|---:|
| First Wayland frame | 34 s | 34 s |
| Zygote verified 4,417 classes | 59.8 s | 60.6 s |
| Entered SystemServer | 90.4 s | 92.1 s |
| Reading configuration | 185.6 s | 189.5 s |
| ActivityManager memory class | 198.2 s | 202.2 s |
| SecondaryZygotePreload | 356.6 s | 362.7 s |
| Making services ready | 513.4 s | 524.5 s |
| Actual SystemUI start | 523.3 s | 536.0 s |
| Actual PermissionController start | 523.4 s | 536.1 s |
| SurfaceFlinger confirms boot finished | Not reached | 717.4 s |
| Boot animation stop timing | Not reached | 717.9 s |
| ActivityManager checkpoint commit | Not reached | 718.8 s |
| Init receives actual boot completed property event | Not reached | 722.8 s |
| Existing observer reads `sys.boot_completed=1` | Not reached | **749.6 s** |
| Real HOME intent selects Launcher3 | Not reached | 770.0 s |
| ActivityManager starts Launcher3 process | Not reached | 775.1 s |
| Launcher displayed log and visible desktop | Not reached | **Not observed** |

The first actual property value 1 was read at guest uptime 747.99 s.
Subsequent `getprop` observations still returned 1 through guest uptime
886.40 s. An earlier init line naming the property without a value
would **not** qualify. The real boot animation stopped; the captured
canvas was initially black and the final 900 s screenshot has a light
gray blank guest surface. No Launcher icons, wallpaper, or UI were
visible, and there is no `Displayed com.android.launcher3/` log.
Actual Launcher startup is distinct from verified rendering. No touch
acceptance was attempted. The explicit 900 s Stop returned an exit
code of 1 and discarded temporary guest data; it was not an Android
orderly shutdown.

The UI itself deliberately still says first frame received because
this is diagnostic observation, not a new product readiness API.

## The lmkd socket really is absent, for a reason

The original stock layer includes the actual 71,040-byte
`/system/bin/lmkd` and an init stanza which declares the reserved
`lmkd` seqpacket socket. The existing compatibility layer
`0d25b9c755baf28145a243be280f28c8527c45b7bdd8b0fba4af33d4d8834336`
adds `disabled` to that stanza. The effective init configuration
`757e4903469a6f0b44afbf736f4620befc51996ce9bc9d527e1a8759b119eb4b`
does not issue the stock `start lmkd` command. The stock
`services.jar`, its ODEX and VDEX are present only in the original
layer; the lean overlays do not replace them. The stock framework
therefore still expects lmkd despite the intentional init-side choice.

This is consistent with the repository's actual source-image policy:

* [POSIX service process groups](../android/patches/system/core/0003-use-posix-service-process-groups.patch)
  skips cgroup setup in the Podish guest.
* [Disable unavailable lmkd at init](../android/patches/system/core/0006-skip-lmkd-on-podish.patch)
  disables real lmkd and skips its process registration on Podish.
* [Suppress unavailable-lmkd retry and wait](../android/patches/frameworks/base/0003-skip-unavailable-lmkd-on-podish.patch)
  makes the framework write path return failure immediately and avoids
  reconnect attempts if the Podish guest intentionally lacks lmkd.
  It does **not** simulate success or claim a daemon exists.

I verified the existing framework patch applies to the pinned
Android 13 r83 `ProcessList.java` in a separate scratch directory
with `git apply --check` and applied it there for inspection. This
is patch validation, not a built or modified framework image.
The actual stock binary and exact overlay stanzas are recorded in
[image audit](browser-android-final-boot-evidence/image-lmkd-audit.txt).

A short real Browser ARM64 guest probe (ordinary Linux import, same
Wasm runtime) successfully read `/proc/meminfo`, while
`/proc/pressure/memory`, `/proc/pressure/cpu`,
`/proc/self/oom_score_adj`, the kernel low-memory-killer parameters,
and memory-pressure cgroup paths all returned ENOENT. The cgroup
paths are not an Android-specific mount-layout test, but the missing
procfs interfaces and stock daemon's documented requirements are
substantial unsupported kernel functionality. The probe runs no
daemon and makes no writes. It exits 0 with the actual capabilities
reported, rather than treating missing interfaces as a synthetic
success.

Do not simply turn the stock **critical** lmkd daemon back on without
implementing its real memory-management dependencies. Do not create
a dummy reserved socket or synthesize lmkd responses. The existing
source patch is the coherent light-guest solution, but the stock
prebuilt fixture hasn't incorporated it.

### A concrete late-boot cost, not an absolute readiness gate

The new run records **9,596** failed reconnect messages (first T+344.7,
last T+900.7 during Stop). More importantly, it records 65 actual
`SLOW OOM ADJ` warnings, each 3,001–3,063 ms, with summed duration
195.916 s. Fifteen (45.375 s summed) precede the init boot-completed
event; fifty (150.541 s summed) follow it. Summed durations are not
necessarily exclusive wall times. Many late calls are sequential and
separated by around three seconds.

The pinned stock
[ProcessList.java](https://github.com/aosp-mirror/platform_frameworks_base/blob/android-13.0.0_r83/services/core/java/com/android/server/am/ProcessList.java)
measures elapsed time around the OOM adjustment request and, on a
missing lmkd connection, waits for up to three reconnect intervals
of 1,000 ms. This matches the concrete 3-second observations, not
just a noisy warning. The current stock image's repeated scheduling
of reconnect messages also explains its retry storm.

It nevertheless boots without the daemon: the actual property becomes
1 in this exact Browser run while retries continue. A historical
native Wayland run of the prepared stock-derived Android userspace
also records actual boot-completed, unlocked user 0 and resumed
QuickstepLauncher while lmkd retries continued. The selected
[historical evidence](browser-android-final-boot-evidence/historical-native-lmkd.txt)
is a different run/platform, not credited as the Browser's result.

## The remaining real Launcher gate

The Android framework's stock readiness chain explains why starting
SystemUI does not prove boot completion. SystemServer readies services,
ActivityManager starts HOME, WindowManager waits for display readiness
and ends the boot animation; ActivityManager then proceeds through
checkpoint commit and the boot-completed phase. See Android 13 r83
[ActivityManagerService.java](https://github.com/aosp-mirror/platform_frameworks_base/blob/android-13.0.0_r83/services/core/java/com/android/server/am/ActivityManagerService.java)
and Android 13
[WindowManagerService.java](https://android.googlesource.com/platform/frameworks/base/+/refs/heads/android13-release/services/core/java/com/android/server/wm/WindowManagerService.java).
The real logs above follow this chain. There is no lmkd-success flag
in this readiness gate.

Actual late-stage problems observed:

* SystemUI PID 658 started at T+536, then timed out executing
  `com.android.systemui/.wallpapers.ImageWallpaper` at T+624.6; the
  guest emitted an ANR at T+651.9, the process died at T+678.5, and
  ActivityManager restarted real SystemUI PID 1034 at T+686.8.
  This is a real app-service timeout, not a fabricated service state.
* HOME first resolved to the encrypted-user fallback activity at
  T+648.9, then the stock provisioning activity at T+740.5.
  The image's **existing** post-boot home probe started at T+723.5,
  after the actual property event. It runs real Android HOME
  resolution/launch commands, and the Android ActivityTaskManager
  itself logged the Launcher intents at T+770.0 and +770.9. We did
  not inject a Home intent, set the property, or change provisioning.
* Launcher PID 1480 was alive. At T+780 its main thread was runnable;
  at T+800 it waited for a Binder reply from SystemServer, code 98.
  At T+820 it waited on code 13; at T+840 it ran again, and at T+860
  and +880 it waited for code 13 from SystemServer with no incoming
  queue backlog and 18 registered loopers. A sampled code and target
  PID alone cannot establish whether the two latter waits were
  the same transaction, what interface they address, or a permanent
  deadlock. They are actual blocked guest calls; there is no proof
  that a single missing service is the remaining root cause.
* SurfaceFlinger also emitted software RenderEngine fence wait
  timeouts and flush failures at T+736.1, +753.1 and +811.9.
  Early boot had similar warnings while producing real animation
  frames. These are a further display-path lead, not established
  as the unique Launcher blocker. No GPU, ANGLE, HWC or input code
  was changed.
* At T+880 the scheduler's 20 s interval included 9.85 s running
  slices and 10.07 s truly idle. This is no longer a uniformly
  CPU-saturated boot. Guest tracked allocation plus cache was
  about 677 MiB of the configured 1.5 GiB; there was no measured
  quota exhaustion. Chrome renderer RSS was much larger. Near
  T+884, two range requests requested 512 KiB and took 2.4 ms
  summed response time. Tarfs transfer is not the measured gate. The existing post-boot home
  observer also runs repeated grep/dumpsys checks against its guest
  log, which can add overhead; it was left identical for comparability.

The new optional Binder diagnostic records a sequence identifier,
elapsed wait, handle, whether still queued/delivered/reply queued,
actual receiving thread status and its immediate nested outgoing
transaction. It records no parcel payload. This is specifically to
distinguish repeated short Binder requests from a single long reply
chain in a subsequent run. The 900-second observation was from the
prior merged build, so it does not retrospectively contain these new
fields. The new diagnostic compiled successfully. A short 80-second startup
smoke of the same image captured a real SurfaceFlinger → HWC Binder
reply at T+80.5 (transaction 1589, handle 3, code 23, age 9 ms,
already delivered to receiver TID 74, which was Ready). The last saved
syscall number is meaningful only when the receiver is waiting. This
checks actual diagnostic metadata, not the final Launcher path; no
further full boot attempt was started beyond the single 900-second
observation. Native Binder regressions passed 11/11, and the new
Browser diagnostic build passed the capability and legacy blocking
I/O probes (both guest exit 0).

## Reproduce

Use the same trusted prepared image metadata and read-only layer
blobs as the [previous profile](browser-android-boot-profile.md).
Publish the diagnostic Browser build and serve it with the original
COOP/COEP local server, then run:

```sh
python3 tests/android/browser-android-boot-observe.py \
    --url http://127.0.0.1:18965 --image /android-lite/image.json \
    --out /tmp/android-final-observation --profile-host \
    --timeout 900 --after-frame 900 \
    --require-boot-completed --require-launcher-displayed
```

The guest property flag is a distinct acceptance criterion, not the
UI status. The optional display-log requirement fails if the guest
never logs the displayed Launcher activity; the corresponding
canvas screenshot still must be visually inspected. The actual run
used the first strict flag, and reports `guest_launcher_displayed_seconds=None`.
The parser tests cover absent, empty, zero, ten, non-guest and
first-frame false positives as well as the actual property and
Launcher log forms.

Read-only runtime capability fixture:

```sh
mkdir -p /tmp/boot-capabilities/root/bin
zig cc -target aarch64-linux-musl -static -O2 \
    tests/android/browser-lmkd-capability-probe.c \
    -o /tmp/boot-capabilities/root/bin/sh
tar -C /tmp/boot-capabilities/root -cf /tmp/boot-capabilities/rootfs.tar bin
python3 tests/android/browser-blocking-io.py --url http://127.0.0.1:18965 \
    --tar /tmp/boot-capabilities/rootfs.tar --out /tmp/boot-capabilities/run \
    --expected 'PASS lmkd capability probe' --timeout 30
python3 -m unittest discover -s tests/android -p test_browser_boot_milestones.py -v
```

## Evidence and next boundary

* [900 s timeline](browser-android-final-boot-evidence/timeline.txt) and
  [compressed original console](browser-android-final-boot-evidence/run-900s-console.log.gz).
* [Canvas before the property](browser-android-final-boot-evidence/canvas-before-boot-flag.png),
  [actual property-time canvas](browser-android-final-boot-evidence/boot-completed-canvas.png),
  [878 s canvas](browser-android-final-boot-evidence/canvas-878s.png) and
  [actual final screenshot](browser-android-final-boot-evidence/final-900s.png).
* [Actual Browser capability probe](browser-android-final-boot-evidence/browser-lmkd-capability.txt)
  and [pinned framework patch check](browser-android-final-boot-evidence/framework-lmkd-patch-check.txt).
* [Real Binder diagnostic smoke](browser-android-final-boot-evidence/binder-diagnostic-smoke.txt),
  [native Binder regression](browser-android-final-boot-evidence/native-binder-tests.txt) and
  [legacy Browser blocking I/O](browser-android-final-boot-evidence/browser-blocking-io-next.txt).

The next useful image work is to build the existing Podish source
framework patch and measure removal of the proven LMKD reconnect
waits (rather than hex-edit the stock ODEX or fake an LMKD socket).
For the remaining visual gate, use the opt-in Binder reply-chain
details to identify the exact receiver and outstanding wait and trace
the real software RenderEngine fences if it is blocked on display
work. No further unbounded waiting was performed. Real boot property
completion is now evidenced; **visible Launcher3 and input remain
unverified**.
