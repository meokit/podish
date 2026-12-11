# Android 13 real-game admission: initial results

Worktree `test/android13-game-compat-profile`, production base
`9cbcaeab`, macOS ARM64, Apple M5 Max. Only tests and documentation
were changed. No user profiles, app data, APKs, private keys, rootfs,
large traces or binaries are included in git. The independent artifact
root for these trials is:

```text
/private/tmp/podish-game-admission.tFe9kY/
```

See [runner instructions](../tests/android/games/README.md) and
[the versioned APK catalog](../tests/android/games/games.json).
These are single diagnostic admissions, not performance comparisons.
There is no gameplay FPS or compatibility PASS. See the
[current admission matrix](#current-admission-matrix) below for later trials.

## APK preflight

The cache at `apks/` was populated only from the pinned official
GitHub releases, except Mindustry, from the signed F-Droid repository
(the current GitHub release has no Android APK). Every listed APK
has a verified API33 signature, signer certificate fingerprint, actual
ARM64 library entries and min SDK 21. Target SDK 35/36 does not imply
Android 13 is unsupported: actual install and launch remain separate gates.

| APK | Version | Source | Result |
|---|---|---|---|
| Shattered Pixel Dungeon | 3.3.8 | [Official release](https://github.com/00-Evan/shattered-pixel-dungeon/releases/tag/v3.3.8) | APK_PREFLIGHT_PASS |
| Mindustry | 8-fdroid-160.8 (1116) | [F-Droid](https://f-droid.org/packages/io.anuke.mindustry/) | APK_PREFLIGHT_PASS |
| SuperTuxKart | 1.5 | [Official release](https://github.com/supertuxkart/stk-code/releases/tag/1.5) | APK_PREFLIGHT_PASS |
| Luanti | 5.18.1 | [Official ARM64 release](https://github.com/luanti-org/luanti/releases/tag/5.18.1) | APK_PREFLIGHT_PASS |
| Unciv | 5.0.5 | [Official release](https://github.com/yairm210/Unciv/releases/tag/5.0.5) | APK_PREFLIGHT_PASS |

Detailed signatures/badging/hash are in `preflight-<game>/`. GitHub's
published asset hashes for STK, Luanti and Unciv matched the downloaded
bytes. Mindustry's hash and signer were taken from the HTTPS F-Droid
artifact, not a third-party APK aggregator.

STK 1.5 Android `lib/arm64-v8a/libmain.so` actually contains
`GEVulkanDriver`, `createVulkanDriver` and Vulkan symbols, and the
APK also contains `libvulkan_freedreno.so`. The
[fixed release source](https://github.com/supertuxkart/stk-code/blob/1.5/src/graphics/irr_driver.cpp)
selects a Vulkan driver and has fallback handling. This is **compiled-in
support**, not proof that the intended guest Vulkan path runs. A Vulkan
trial must identify actual driver and no fallback.

Godot Squash the Creeps is pinned to
[Godot 4.3-stable](https://github.com/godotengine/godot-builds/releases/tag/4.3-stable)
and [demo commit 52e30044658448149b04e8f69b475eebbfbd8f6e](https://github.com/godotengine/godot-demo-projects/tree/52e30044658448149b04e8f69b475eebbfbd8f6e/3d/squash_the_creeps).
The official engine and export-template SHA512 file was fetched and the
specific digests pinned in the catalog. Android ARM64 exports are not
yet built: use the same demo/seed/route, two independent local exports
(Compatibility/opengl3 and Mobile/vulkan), a test-only signing key and
verify actual renderer before admission. Preserve upstream licenses.
Godot TPS is P1, source commit a82f15448e9b015440d3bbdf5e10801b260c4e9f declares engine feature 4.7; compatible stable engine/export is pending. GRID is P2 pending license,
not downloaded or run.

## Native ANGLE: SPD initial admission

Artifacts: `native/`. CLI SHA256
`bb37ff99eab4674d4969708eb27333623c8921f554e8f43a74a5f93106f31588`.
Fixture from the existing real SurfaceFlinger ANGLE stock-window test.
A prior 170-second preflight in `/private/tmp/podish-game-compat.H0yuji/native/`
had not reached app admission. This trial used a single 240s boot budget,
one vCPU, 540×320 dpi120 requested 60fps, exact JIT, no explicit guest
memory quota; real guest MemTotal 2,097,152 kB. It ran ~200 seconds and
completed its admission probe, then the runner stopped its own CLI.

The native `runner.log` includes these real lines:

```text
GAME_ADMISSION PROBE_STARTED
GAME_ADMISSION BOOT_READY
Success
GAME_ADMISSION INSTALL_RC=0
Status: ok
LaunchState: UNKNOWN (0)
Activity: com.shatteredpixel.shatteredpixeldungeon/.android.AndroidLauncher
WaitTime: 13460
GAME_ADMISSION START_RC=0
GAME_ADMISSION ACTIVITY_EVIDENCE_BEGIN
      mVisibleRequested=false mVisible=false mClientVisible=true reportedDrawn=false reportedVisible=false
GAME_ADMISSION ACTIVITY_EVIDENCE_END
GAME_ADMISSION DONE
```

The Task and ActivityRecord exist, but no actual game process start,
game-focused or resumed activity, drawn/visible window or game frame is
recorded. **BLOCKED_AT_LAUNCH**, not a game compatibility failure.

The system itself exhibits graphics and activity-transition failures.
From actual Android logcat:

```text
I/RenderEngine(   85): renderer  : ANGLE (Apple, ANGLE Metal Renderer: Apple M5 Max, Version 27.2.1 (Build 26B131))
E/OpenGLRenderer(  386): GL error:  GL_INVALID_OPERATION
E/AndroidRuntime(  386): FATAL EXCEPTION: main
E/AndroidRuntime(  386): Process: com.android.systemui, PID: 386
E/AndroidRuntime(  386): java.lang.NullPointerException: Attempt to invoke virtual method 'boolean android.graphics.Bitmap.isRecycled()' on a null object reference
E/AndroidRuntime(  386):     at com.android.systemui.navigationbar.buttons.KeyButtonDrawable.draw(KeyButtonDrawable.java:368)
W/KeyguardServiceWrapper(  200): android.os.DeadObjectException
I/wm_set_keyguard_shown(  200): [0,1,0,0,0,setKeyguardShown]
W/WindowManager(  200): Keyguard drawn timeout. Setting mKeyguardDrawComplete
E/GraphicBufferAllocator(   85): Failed to allocate (540 x 320) layerCount 1 format 1 usage b33: 3
E/SurfaceFlinger(   85): captureScreenCommon: Buffer failed to allocate: 3
```

The 0-byte `admission.png` is a capture failure; it is not evidence of
black game pixels. Usage `0xb33` includes the SW_WRITE bits which the
[linear gralloc contract](../android/patches/vendor/redroid/0003-add-podish-linear-gralloc.patch)
intentionally rejects. This supplies a concrete independent allocator
reproducer: boot the same stock fixture, execute real `screencap -p`,
observe allocation usage/error. Do not weaken that boundary to pass a
test. The runner now offers the existing real CLI window capture by
owned PID, plus normal wake and non-secure keyguard dismissal and
a bounded further focus observation window. The original trial did not
contain these follow-up additions: its exact guest script and argv
remain in its artifact directory. SystemUI crashes and lmkd socket
reconnect failures are platform evidence, not a diagnosed root cause
of all game behavior.

Raw files: `native/android-trial/output/{runner.log,logcat.txt,admission.png}`,
`native/android-trial/engine.log`, `native/boot.log`, `native/host.csv`,
`native/boot-sample.txt`. The sample was taken during diagnostic boot,
not a gameplay performance window.

## Browser ANGLE WebGPU: observer qualification

The earlier production publish at
`/private/tmp/podish-dirty-cleanup.weXTez/browser/wwwroot` was cloned
to a new loopback site, with the known hardware Android image plus a
fresh appended APK/script layer. No original store was changed.

- `browser/`: Playwright default `--use-angle` resulted in
  `--use-gl=disabled` and ANGLE GPU display initialization failed
  with undefined adapter features, before guest admission. RUNNER_ERROR.
- `browser-retry/`: omitting that flag confirmed a real
  `ANGLE WebGPU adapter vendor=apple architecture=metal-3` and
  `Android displayed its first WebGPU client target` at T+150.264s.
  This is the actual compositor boot frame, not the game. The normal
  warn-level publish filters all guest kmsg; this run was stopped rather
  than waiting indefinitely without evidence. Treat it as
  OBSERVABILITY_BLOCKED; the raw runner exception records the operator
  closing the owned browser. Its PNG is 540×320 (file metadata only),
  SHA256 `381eb0b4147fcc1dd3793b0f80624bb2e88a93af913feb62740cf4c6cb458570`,
  QA pending, never visually inspected.

For real guest observations, the same production source at 9cbcaeab
was published in this independent worktree with the existing
`-p:PodishBootProfile=true` option and the existing ARM64 Wasm
native archive copied read-only into the worktree. Build and input
digest logs are `browser-diagnostic-build.log` and
`browser-diagnostic-native-input.sha256`; no production source was
changed. The resulting publish is `browser-diagnostic-publish/`.
The stock Browser legacy hardware config is 540×320 dpi120, requested
30fps, one vCPU, 1536 MiB guest memory, JIT exact + 8 MiB BlockCache.
These settings and the diagnostic instrumentation are not directly
comparable to the native run.

### Browser diagnostic SPD admission (first measured launch)

Artifacts: `browser-diagnostic/` (`console.log`, `guest-markers.log`,
`host.csv`, `http.log`, `config.json`, `summary.json`, `qa.json`).
The actual framework reached boot before the packager/launcher gate:

| Host monotonic elapsed | Actual evidence |
|---:|---|
| 0.651s | ANGLE WebGPU adapter vendor=apple architecture=metal-3 |
| 18.316s | RenderEngine renderer ANGLE (WebGPU, WebGPU, ) |
| 148.654s | first actual WebGPU client target |
| 185.894s | init started guest admission script |
| 191.614s | guest boot_completed=1 |
| 193.102s | GAME_ADMISSION BOOT_READY (PM/AM and user unlock) |
| 249.447s / 249.522s | pm install Success / INSTALL_RC=0 |
| 250.395s | am start -W targeting SPD |
| 255.468s | ActivityManager started SPD PID 1133 |
| 283.387s | SPD PID 1133 loaded libGLES_podish_webgpu.so |
| 367.373s | am command produced Status: ok, LaunchState: COLD, TotalTime: 116845, WaitTime: 116977, Complete |
| 367.521s | GAME_ADMISSION START_RC=124 (guest timeout) |

No actual focused/resumed/visible game evidence was collected because
the start command hit its timeout, despite eventual Status: ok. The
result is **BLOCKED_AT_LAUNCH**, not FAIL. App process loading the GLES
HAL is stronger evidence than SurfaceFlinger alone, but does not
establish correct game rendering. The guest's framework provision and
Launcher3 transitions also timed out; the diagnostic Binder observation
recorded SPD main PID 1133 still awaiting SystemServer reply for the
same transaction at elapsed 260.870s (age 4198ms) and 280.872s
(age 24202ms). These are useful platform scheduling/Binder leads,
not proof of a Binder implementation defect.

Two untouched screenshots are captured:

| Artifact | Dimensions | SHA256 | QA |
|---|---|---|---|
| boot-frame.png | 540×320 | 07410d544790f3badae1526b4a9cd42e94771bcb6d05465ded01c9715d7a252d | needs_review (boot) |
| end-boot.png | 540×320 | 13750706e773b9398f9005dcac78a3e029ce9fe3080a05796ca1932d8f418dde | needs_review (end of admission attempt) |

No one or AI inspected the actual pixels during this run. The second
file is larger than the first, but file size/hash is not game evidence.
Neither is labelled as a first gameplay frame. The profiler and host
memory/CPU samples are diagnostic only; no GPU busy or gameplay FPS
is reported. Since the measured launch was ~117 seconds, a single
bounded follow-up raises the guest am-start deadline from 60 to 180
seconds and the host app-stage budget to 420 seconds; it still requires
actual resumed/focused Activity evidence and captures failure details.

## Native ANGLE follow-up: confirmed common libhwui fault

Artifacts: `native-retry/`. This follow-up used the normal
wake/dismiss-keyguard commands, repeated focus observations, and a
screenshot of the exact CLI-owned host window. The actual boot and
install gates passed a second time. Native host observation:
BOOT_READY at 181.148s, INSTALL_RC=0 at 193.219s, START_RC=0 at
243.586s, DONE at 275.822s.

This time the actual game process started; the logcat sequence is
decisive (selected lines):

```text
I/ActivityManager(  201): Start proc 1547:com.shatteredpixel.shatteredpixeldungeon/u0a77 for next-top-activity
I/wm_on_create_called( 1547): [228012285,com.shatteredpixel.shatteredpixeldungeon.android.AndroidLauncher,performCreate]
I/wm_on_start_called( 1547): [228012285,com.shatteredpixel.shatteredpixeldungeon.android.AndroidLauncher,handleStartActivity]
I/wm_on_resume_called( 1547): [228012285,com.shatteredpixel.shatteredpixeldungeon.android.AndroidLauncher,RESUME_ACTIVITY]
I/wm_on_top_resumed_gained_called( 1547): [228012285,com.shatteredpixel.shatteredpixeldungeon.android.AndroidLauncher,topStateChangedWhenResumed]
D/libEGL  ( 1547): loaded /vendor/lib64/egl/libGLES_podish_host.so
I/AndroidGraphics( 1547): OGL renderer: ANGLE (Apple, ANGLE Metal Renderer: Apple M5 Max, Version 27.2.1 (Build 26B131))
I/AndroidGraphics( 1547): OGL version: OpenGL ES 2.0 (ANGLE 2.1.1 git hash: 3a08fe158c95)
F/libc    ( 1547): Fatal signal 11 (SIGSEGV), code 1 (SEGV_MAPERR), fault addr 0x20 in tid 1649 (hwuiTask1), pid 1547 (hwuiTask1)
W/GLThread( 1547): eglSwapBuffers failed: EGL_BAD_ACCESS
I/Zygote  (  119): Process 1547 exited due to signal 11 (Segmentation fault)
```

The app itself reported the intended real GLES backend. Its crash
prevents a compatibility PASS. The initial generic launch parser
reported BLOCKED_AT_LAUNCH because no successful stable focus snapshot
was collected; the new PID-correlated fatal-event parser now classifies
these actual logs as **FAIL_APP_CRASH (shared platform fault)** and
preserves the old raw summary. See the normalized
[crash evidence](android13-game-admission-evidence/native-shared-fault.json)
and raw `native-retry/crash-evidence.json`.

This is a common **framework/HWUI** fault, not evidence of a defect
specific to SPD. Stock `com.android.settings/.FallbackHome` died at
exactly the same fault address and guest PC/LR at least four times
before SPD install; real Launcher3 also died at the same location:

| Process | PID | TID | Signal | Fault address | PC | LR |
|---|---:|---:|---:|---|---|---|
| Settings FallbackHome | 640 | 672 | 11 | 0x20 | E31EFC90 | E30787C4 |
| Settings FallbackHome | 726 | 815 | 11 | 0x20 | E31EFC90 | E30787C4 |
| Settings FallbackHome | 968 | 1030 | 11 | 0x20 | E31EFC90 | E30787C4 |
| Settings FallbackHome | 1061 | 1143 | 11 | 0x20 | E31EFC90 | E30787C4 |
| SPD | 1547 | 1649 | 11 | 0x20 | E31EFC90 | E30787C4 |
| Launcher3 | 774 | 1791 | 11 | 0x20 | E31EFC90 | E30787C4 |

**Localization:** the engine log prints the instruction bytes and
executable mapping `0xe3000000-0xe34fc000`. The exact guest
`system/lib64/libhwui.so` was extracted from the test OCI layer
(read-only), SHA256
`cf976e786e5e3cfea577f0f5323a510ffed14bfae469a2827a83a3dd2010d70d`.
Its ELF text LOAD is at 0x200000, hence load base 0xe2e00000 and the
fault instruction is at file/virtual offset **0x3efc90**. The 16 bytes
reported by the fault match exactly once in the binary at that offset.
The ARM64 disassembly there is a load from x0+0x20, consistent with a
null object dereference. The LR maps to libhwui+0x2787c4, immediately
after a branch to libhwui+0x3efc80. The binary is stripped, so the
nearest exported symbol label is not a reliable function name.
Raw disassembly and binary hash are in `native-retry/symbols/hwui-fault.txt`.
The EGL_BAD_ACCESS warning is recorded *after* the fatal fault; do not
assert it caused the crash.

Minimal platform reproducer: boot the same stock ANGLE fixture, even
without installing a game, and observe FallbackHome starting and
faulting in the engine/logcat. For the game reproducer, run the single
SPD admission command from the README. Neither requires changing the
GPU advertisement, disabling security checks, provisioning settings
or adding any workaround to the game. Next platform diagnostic should
trace the libhwui object creation/graphics path producing that null
object, then reproduce stock FallbackHome without crash before
rerunning the game suite. No production source was changed here.

Real host screenshot `native-retry/native-window.png` is 1080×704
(retina host window with titlebar, guest framebuffer 540×320),
SHA256 `bf10763bd5d02f5ca6dead4bb9e43b7e9623c2de49ad7af53bf53ffb44957497`.
It is captured by the owned CLI PID, no image interpretation was
performed. Guest screencap remains 0 bytes and is explicitly failed
capture. See `qa.json` and `capture.log`.

This common fault is sufficient to stop later Native ANGLE games:
Mindustry, STK, Luanti and Godot are NOT_RUN on that backend rather
than incorrectly assigning them a game-level FAIL. The batch runner
now stops after the same actual app/stock fatal fault signature;
an unrelated stock crash alone cannot falsely mark an app failed.

## Browser ANGLE follow-up: visible Activity, system confirmation focus gate

Artifacts: `browser-final/`. This was a fresh profile with the one
measured launch timeout adjustment (180s) and the same diagnostic
publish / hardware image. Results:

| Gate | Host elapsed / evidence |
|---|---|
| Hardware client target | 148.435s |
| Actual boot ready | 205.305s |
| Successful install | 229.861s |
| Actual SPD process start | 266.211s, PID 1160 |
| App process loads GLES HAL | 284.662s, libGLES_podish_webgpu.so |
| am start -W | T+294.929s, RC=0, Status ok, COLD, TotalTime=64062ms, WaitTime=64102ms |
| ActivityManager | topResumedActivity SPD, visible=true, reportedDrawn=true, reportedVisible=true |
| WindowManager, all six snapshots | mFocusedApp SPD, but mCurrentFocus **ImmersiveModeConfirmation** |
| End | 356.677s DONE |

The activity now genuinely reached a resumed and drawn-visible state.
However, **the normal Android first-fullscreen confirmation owns the
input focus**, so it does not pass the full game focus/input gate.
Classify as BLOCKED_AT_SYSTEM_DIALOG (the older raw summary uses
BLOCKED_AT_LAUNCH). This is not a crash or an incompatible game.
Actual system compositor renderer and the app PID's GLES HAL loading
were observed; the game-specific glGetString renderer log has not
yet been captured.

The actual canvas is saved, not interpreted:

| File | Dimensions | SHA256 | QA |
|---|---|---|---|
| boot-frame.png | 540×320 | 6447b1e35bd37c206d1051fcfdfb06090191d55523f185c4a242bc95dbcbca85 | needs_review |
| end-admission.png | 540×320 | 5986d808e89c727a423a76053771e215f06ddc2c51b4cb9fe5d0684e4f20c295 | needs_review |

A subsequent optional system confirmation action uses real Android UI
hierarchy evidence and a single actual Browser canvas touch, not image
analysis or a secure setting override. It accepts only the exact
Android framework `android:id/ok` button from
[Android 13 immersive confirmation layout](https://android.googlesource.com/platform/frameworks/base/+/android-13.0.0_r1/core/res/res/layout/immersive_mode_cling.xml)
when the observed focus is still ImmersiveModeConfirmation, and only
if the hierarchy provides unambiguous in-bounds coordinates. If not,
it saves evidence and leaves the gate blocked. The capture is still
only an admission artifact, not gameplay.

## Native Zink/KosmicKrisp: independent shared-framework control

Artifacts: `native-zink/`. A fresh clone of the native Zink
stock-window fixture used explicit `PODISH_HOST_GL_BACKEND=zink`,
host Zink library, host KosmicKrisp ICD and real CLI compositor;
it did not enable direct guest Vulkan. The actual SurfaceFlinger
renderer was:

```text
I/RenderEngine(   86): renderer  : zink Vulkan 1.4(Apple M5 Max (Driver Unknown))
I/RenderEngine(   86): version   : OpenGL ES 2.0 Mesa 25.0.7
```

Framework services began, but the actual guest admission script
never signaled BOOT_READY in the 240-second bound. No package install
or game Activity occurred. **BLOCKED_AT_BOOT**, not game incompatibility.

Independent stock FallbackHome crashes again match the native ANGLE
fault, despite a different library ASLR base:

| Stock Settings PID | TID | Signal | Fault address | PC | LR |
|---:|---:|---:|---|---|---|
| 616 | 676 | 11 | 0x20 | E99EFC90 | E98787C4 |
| 773 | 891 | 11 | 0x20 | E99EFC90 | E98787C4 |
| 1001 | 1055 | 11 | 0x20 | E99EFC90 | E98787C4 |

Executable mapping `0xe9800000-0xe9cfc000`, identical stock libhwui
ELF text LOAD at 0x200000, so base 0xe9600000. Normalized PC and LR
are the same **libhwui+0x3efc90 / libhwui+0x2787c4**. This independently
confirms the shared native framework/HWUI problem across ANGLE
and Zink; it does not identify whether guest HWUI, renderer contract
or emulator execution caused the missing object.

The runner saved its own actual CLI window at 241.744s (1080×704
retina window, not game framebuffer):
`native-zink/native-window.png`, SHA256
`bf2949ab795c27472b449bb84dd2f9b0d8e96f7e803fd8d1f270c25c22d10493`.
QA status needs_review, not a game image. Subsequent P0/P1 game
trials on Zink are NOT_RUN due to this common boot gate.

## Final targeted Browser system confirmation trial

Artifacts: `browser-modal/`, using the exact same virtual-device
configuration, 180s am-start deadline and the opt-in
`--dismiss-system-dialog`. No additional timeout extension.

- First hardware client target at 153.331s, BOOT_READY at 192.880s,
  install Success at 250.753s, app PID 1138 started at 287.460s.
- `am start -W` returned Status ok / COLD / WaitTime 54260ms /
  RC=0 at 306.132s. Actual Activity snapshots again show resumed,
  visible and reported drawn, with `ImmersiveModeConfirmation`
  holding the current window focus.
- At 322.758–322.979s, guest UI hierarchy inspection reported no
  exact `android:id/ok` candidate. The saved `system-modal.xml`
  is the **filtered candidate list**, not necessarily an empty full
  hierarchy. At 324.742s the host logged:
  `GAME_HOST recognized system modal button not found; no touch`.
  No coordinate was guessed, no secure setting changed, no touch
  was injected. All remaining snapshots had the same modal focus.
- DONE at 390.390s; actual final canvas saved at 391.139s. Outcome
  **BLOCKED_AT_SYSTEM_DIALOG**, confirmed by the current parser.
  No game PID fatal event/ANR was found in these observed logs, but
  that is not a stability pass.

| PNG | Dimensions | SHA256 | Review |
|---|---|---|---|
| browser-modal/boot-frame.png | 540×320 | 8bb8d3703f87548697023c99fb703669a649f9758b1359e270f7c7fbb743a399 | needs_review |
| browser-modal/end-admission.png | 540×320 | 916ddbcbfad16f9f3e3efb0617909b4a09c4f8cca948e2ba6b76ab3ca7c8a043 | needs_review |

Stop further identical admissions here. The remaining Browser gate
requires a later separate visual review / approved deterministic
system-modal touch target, as requested, before scripted game-scene
input. The system modal is normal Android UI; do not label the game
incompatible or conclude that every other Browser game would
encounter it.

## Initial admission matrix (historical)

APK preflight is distinct from real app admission. The complete
40-pair structured matrix is in
[results.json](android13-game-admission-evidence/results.json) and
external `matrix.json` / `matrix.csv`.

| Game | APK preflight | Native ANGLE | Native Zink | Browser ANGLE |
|---|---|---|---|---|
| SPD 3.3.8 | PASS | FAIL_APP_CRASH (shared platform fault) | BLOCKED_AT_BOOT | BLOCKED_AT_SYSTEM_DIALOG |
| Mindustry 160.8 | PASS | NOT_RUN | NOT_RUN | NOT_RUN |
| STK 1.5 | PASS | NOT_RUN | NOT_RUN | NOT_RUN |
| Luanti 5.18.1 | PASS | NOT_RUN | NOT_RUN | NOT_RUN |
| Godot Squash | PENDING_LOCAL_EXPORT | NOT_RUN | NOT_RUN | NOT_RUN |
| Unciv 5.0.5 | PASS | NOT_RUN | NOT_RUN | NOT_RUN |
| Godot TPS | PENDING_COMPATIBLE_STABLE_ENGINE_EXPORT | NOT_RUN | NOT_RUN | NOT_RUN |
| GRID Autosport | PENDING_LICENSE | NOT_RUN | NOT_RUN | NOT_RUN |

Native generated lightweight Vulkan / KosmicKrisp (trusted mode A)
game trials are NOT_RUN: the controlled Godot Vulkan APK export is
not yet built and STK's actual runtime Vulkan selection is not proven.
Browser direct Vulkan is NOT_SUPPORTED. No software Vulkan control
was run. All sound, game-scene input, sustained gameplay framing,
pause/resume, save/re-entry and benchmark gates remain untested.

The user requested future image QA instead of default AI review.
All valid PNGs, including system and post-crash captures, are listed
with SHA256, dimensions, timestamps, scene IDs and expected checks
in the external `qa-review-plan.json`. Two 0-byte native guest
screencap files are explicitly failed captures. Start later QA with
`browser-modal/end-admission.png` and
`browser-final/end-admission.png`. Only a later approved reviewer
can establish whether those actual pixels show a game/menu and
identify a normal system-confirmation touch target. There are no
unverified files named menu or first-game-frame.

## Resource diagnostics and reproduction

These were diagnostic admissions, **not a performance comparison**.
Observed peak host RSS among the periodic samples (native single
CLI process, Browser sum of Chromium children) is 6.601 / 7.476 /
5.479 GiB for native initial / native follow-up / Zink, and 3.748 /
3.791 / 4.123 GiB for the three instrumented Browser admissions.
Do not compare those measurements as steady-state usage: guest
memory/FPS budgets, instrumentation and stage duration differ.
Actual host CPU/RSS samples are in each `host.csv`; native initial
`boot-sample.txt` is a separate diagnostic sample; Browser
`console.log` retains existing scheduler/Binder/cache/memory profile
observations. Game RSS, GPU busy time, real game frame timestamps and
performance statistics are N/A. No screenshot, screen refresh, boot
frame or Android gfxinfo value was converted to game FPS.

The single-game and batch run commands are in the README; for the
specific local artifacts on this host, the last Browser qualification
can be replayed with a new independent directory:

```sh
root=$(cat /private/tmp/podish-game-admission-dir)
out=$(mktemp -d /tmp/game-replay.XXXXXX)
python3 tests/android/games/run.py --game shattered --backend browser-angle \
  --dismiss-system-dialog \
  --apk "$root/apks/ShatteredPD-v3.3.8-Android.apk" \
  --build-tools "$HOME/Library/Android/sdk/build-tools/35.0.0" \
  --wwwroot "$root/browser-diagnostic-publish/wwwroot" \
  --base-image /private/tmp/podish-browser-gpu-display.eDTMNu/full-android-image-webgpu-fence/image.json \
  --chrome "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" \
  --out "$out/browser"
```

Native exact executable argv, clone/config paths and environment are
in `native-retry/config.json` and `native-zink/config.json`; use
source fixture and library paths with the new output directory as
described in the README. The immutable offline re-analysis of all
actual admissions is `final-analysis/results.json` and
`final-analysis/results.csv`, including earlier recorded and current
parser status. The metadata-only batch is `preflight-batch/summary.csv`.
All parser tests are synthetic and separate from these real logs.

## Follow-up: real graphics fixes and new admissions

The preceding sections are the initial test results at the original base.
The following independent diagnostic runs are from the follow-up worktree,
with separate output directories under:

```text
/private/tmp/podish-game-hwui-debug.qswy0C/
```

These runs did not reach a validated gameplay scene. The component
regressions are not substitutes for the game gates, and no performance
samples are reported as game FPS.

| Change | Real component evidence | Full-game result |
|---|---|---|
| `ce5cd9eb`: complete RGBA8 EGLImage upload | Native ANGLE and Zink Bionic writer fixture validates the actual asymmetric pixel pattern and GPU publication | Previously failing SystemUI/HWUI initialization progressed further |
| `3cbbc07c`: expose supported RGB8/RGBA8 renderbuffer capability | Both real native GLES drivers pass an ES2 renderbuffer clear/readback; prior stock HWUI null-surface fault no longer observed | SPD resumed/drawn/focused on ANGLE; Zink reached real GL renderer but window content was black |
| `9195734f`: allocate untouched ANGLE draw attachment before copying | Standalone host regression, Bionic EGLImage fixtures, and stock SurfaceFlinger real composition passed | SPD first real GL swap acquired fence without the prior BAD_ACCESS; host window remained black, no verified game frame |
| `6d97fe88`: Browser ES2 client vertex arrays | Real WebGPU ANGLE guest fixture correctly renders client attributes with sparse EBO and client indices; ES3 and dynamic window regressions passed | New full SPD run installed and started; game PID died with SIGKILL of unknown cause before focus gate; final canvas is Android launcher, not game UI |

Selected raw files per trial:

- `angle-fresh-fixed/`: native ANGLE SPD first-swap diagnosis, actual
  host screenshot black; `qa-agent-review.json` is independent visual
  review. The empty guest screencap is not a successful screenshot.
- `zink-present-diag/`: native Zink SPD actual renderer/late first swap,
  independent review of its black host window in `qa-agent-review.json`.
- `browser-shattered-client-arrays/`: real Browser boot, install and
  start; `guest-markers.log` records the game process death and exit signal 9.
  `end-admission.png` and `qa-agent-review.json` establish Android launcher,
  **not** a game title or a visible confirmation target. This trial cannot
  verify whether the component text fix corrects the full game menu.

### Godot fixed demo export and actual native Vulkan trials

`f5cd9e50` adds reproducible export of the pinned official Godot 4.3
engine/template and demo checkout. Actual ARM64 signed APKs (local disposable
key, verified API 33 metadata) are in `godot-export-verified2/`:
`export-manifest.json`, `squash-gles.apk`, and `squash-vulkan.apk`.
The Mobile variant explicitly requires a Vulkan RenderingDevice; it is
not considered successful on an implicit GLES fallback. Direct Browser
Vulkan remains `NOT_SUPPORTED`; the existing native Zink ES2-only profile
cannot run Godot's GLES3 Compatibility variant.

The actual `godot-vulkan-admission/` trial selected Apple/KosmicKrisp
Vulkan 1.4 in Godot's Forward Mobile renderer. It then terminated the host
process with SIGSEGV, without producing a validated game frame. This is
`BLOCKED_AT_HOST_RUNTIME`, not proof of a guest app crash. A subsequent
`godot-vulkan-crash-report/` run instead paused/stopped the activity while
the system was sleeping, then Godot's native teardown/reinitialization
asserted and its guest PID exited on SIGTRAP. The offline parser regression
now correctly reports this distinct `FAIL_APP_CRASH` result in
`reanalyze-godot-guest-trap/results.json`; it does not infer a cause for the
unexplained Browser SPD SIGKILL.

Another normal Godot trial, `godot-vulkan-crash-report-awake/`, independently
terminated with a host SIGSEGV. The opt-in .NET in-process crash report in
`boot.log` identifies the crashed managed stack beginning with
`AArch64Native.RunSlice`, `FiberTask.RunSlice`, and `KernelScheduler.Run`.
The OS report for the same test process identifies a native memory-copy
fault within the CPU guest write path. This does **not** identify the
mapping owner or prove either a Vulkan ABI bug or a CPU implementation bug.
The report is raw external diagnostic data, not a compatibility pass or
an exploit reproduction. `reanalyze-godot-managed-crash/results.json`
retains the actual managed crash-report reference.

The last trial used a recorded experimental ordinary display-timeout
setting and a second wake request after install; the old timeout was already
very long. The experiment does not establish the cause of the previous
sleep event, and the timeout mutation was not committed to the runner.
The default runner retains the original fresh-profile behavior.

### Mindustry Native ANGLE admission

`mindustry-native-angle/` is a fresh official F-Droid APK admission. The
actual install succeeded, but the game GLThread raised Java
`IllegalArgumentException` in Android's EGL JNI create-context method
(`GLSurfaceView20.ContextFactory`). This is a guest app crash, not a host
crash; the final host window contains uniform grey, not a game scene.
The raw game log, launcher evidence and `qa-agent-review.json` are retained.

The pinned APK's configuration requests RGB888 with zero alpha bits,
depth at least 16, stencil at least 0, and enables GLES3. Its Arc chooser
filters the enumerated EGL configurations by exact RGBA component sizes;
no suitable config causes it to return a null selection. The guest bridge
currently exposes a single RGBA8888 config. Direct host EGL enumeration
found all ten Metal ANGLE configs had alpha=8; the native Zink EGL driver
had actual RGB888 alpha=0 depth=24 configs (but the current guest Zink
profile supports only GLES2). These are separate host capabilities, not
proof of guest support or presentation. Do not advertise an opaque config
until actual opaque surface semantics and presentation are implemented and
verified. The signed game APK was not modified to work around its chooser.

### Additional Native ANGLE games

The selected sequential sweep `native-angle-remaining/` preserves the
per-game artifacts and current `summary.csv`. These are diagnostic
admissions, not benchmarks.

- **SuperTuxKart 1.5**: `stk/` reached framework boot; PackageInstaller
  rejected the 175 MiB official APK (`INSTALL_RC=255`, `Requested internal
  only, but not enough space`). `BLOCKED_AT_INSTALL`, no renderer evidence.
  A separate real disk-backed upper is a distinct storage configuration;
  never change PackageInstaller's available-space check.
- **Luanti 5.18.1**: `luanti/` installed, then Java application initialization
  failed in `LuantiDocumentsProvider.onCreate` because its external files
  directory was null. Actual vold logs report `/dev/fuse` missing and
  failure to mount the emulated shared storage volume. This is a storage
  platform blocker before game graphics, not GPU incompatibility. The
  final grey window is not game content (`qa-agent-review.json`).
- **Godot Squash GLES**: `godot-squash/` installed and reached a genuinely
  focused, resumed, drawn activity, sustained the 30-second diagnostic
  observation, and reported the actual OpenGL ES 3.0 ANGLE Metal renderer;
  `PODISH_GAME_RENDERER rd=false`. Independent screenshot review identifies
  the real arena and retry screen, but the whole game view is vertically
  inverted (upside-down score and retry text). This is an actual rendered
  game frame with failed orientation QA, not evidence of correct gameplay.
  No input sequence, stable performance trial or game FPS was established.

### Capacity contract for large Android APKs

The old native STK install failed before game launch: the actual APK was
175 MiB, while guest `df -k /data` reported 256 MiB total and 128 MiB
available regardless of backing filesystem. The syscall implementation
returned those fixed values for every statfs/fstatfs ABI. This prevented
Android's genuine PackageInstaller space check from admitting an otherwise
verified APK. The fixed 4.3-compatible Godot TPS GLES APK is even larger
(466 MiB), so its metadata preflight is not a runtime admission.

The capacity contract now queries the resolved mount's actual superblock.
A quota-limited tmpfs reports the supported limit and actual accounted file
usage, bounded by the runtime memory quota/headroom. An unconstrained tmpfs
uses the runtime's real configured memory quota, if available. Overlay
capacity comes from its writable upper; native SilkFS and hostfs use the
actual backing volume's available/free capacity, not a different host
volume. Unknown capacity is conservatively zero; no inode quota is invented.
These values are converted to the same guest page-sized blocks for all
statfs/fstatfs ABI variants. The original memory quota and Android's
PackageInstaller check remain unchanged. Use `--fs-backend overlay-silkfs`
for a separately allocated disk-backed admission where appropriate; report
the actual distinct storage configuration and `df` output.

Actual new stock Native ANGLE run `stk-native-angle-real-capacity/`
used the distinct real `overlay-silkfs` backing. Guest `df` reported
1,948,404,040 KiB total and 782,762,648 KiB available on that backing
volume at the time of measurement. The unmodified PackageInstaller now
returned `Success` / `INSTALL_RC=0`; the real activity started and became
focused, and STK reported OpenGL ES 3.0 ANGLE Metal on Apple M5 Max, shader
compilation and GLSL initialization. The subsequent guest SDLTimer thread
exited with SIGILL, so this is a new separate guest app blocker, not a
storage failure or gameplay PASS. The final screenshot shows Android
wallpaper after app exit; the raw runner/guest logs and independent
`qa-agent-review.json` are retained. No host crash or gameplay FPS was observed.

The correct mixed-guest native build passed all six new statfs capacity
cases (AArch64 and both i386 ABI widths), 1954 VFS/syscall and 256 Core
regressions. An earlier broad run with an AArch64-only native binary was
invalid for i386 instruction tests and aborted; it is not used as successful
evidence. Raw test logs are `statfs-tests-mixed.log`,
`statfs-vfs-syscalls-mixed.log`, and `statfs-core-mixed.log`.

### Godot TPS GLES actual admission

The pinned 466 MiB official demo local export was installed with the actual
disk-backed overlay and unchanged PackageInstaller check in
`tps-native-angle-real-capacity/`. Its framework/install/launch and focused,
resumed, drawn activity gates succeeded; guest logs identify Godot 4.3
Compatibility, OpenGL ES 3.0 ANGLE Metal and `PODISH_GAME_RENDERER rd=false`.
No app fatal or host runtime failure was reported in the bounded 30-second
observation. Independent QA of the saved actual 1080×704 native host-window
capture shows a uniform grey content area, no scene or controls; the guest
screencap file was invalid (zero bytes). `qa-agent-review.json` records the
actual capture hash and NO_GAME_FRAME. This is admission only, not gameplay,
input, or performance PASS.

### Temporary overlay default admission

The default Native temporary-overlay runner now passes the configured memory
budget from `spec/android/device-v1.json` (1536 MiB), rather than leaving
the guest runtime quota unspecified. In the actual
`shattered-angle-default-real-capacity/` trial, guest MemTotal was
1,572,864 KiB and `df -k /data` reported 2,097,152 KiB total and
2,093,328 KiB available. The native writable overlay upper currently has
its own memory context and actual default 2 GiB page-pool quota, separate
from the requested guest memory budget. This is not a fabricated 1536 MiB
filesystem claim. With the actual reported capacity, unmodified pm install
succeeded; am start and drawn/focused/resumed activity evidence and game
GLES2 ANGLE Metal renderer were observed. The captured host window
shows the upright Android immersive "Viewing full screen" confirmation
over black, not a game frame. No input was issued because the trial was
already finished on review. `qa-agent-review.json` records the capture hash
and SYSTEM_MODAL; gameplay and performance remain unestablished.

The Browser diagnostic publish from the same statfs source also succeeded
(`browser-capacity-publish.log`). The short standalone normal guest
regression uses the actual Browser indexed-layer + temporary upper, default
Android device profile, and real WebGPU session (no full framework boot).
Reproduce against a current native CLI and Browser publish with matching
ANGLE assets:

```sh
tests/android/run-statfs-capacity-browser.sh "$cli" "$wwwroot" "$new_external_out"
```

Actual AArch64 guest output in `browser-capacity-probe/probe.log`:

```text
statfs blocks=393216 free=393191 available=393191 block_size=4096
fstatfs blocks=393216 free=393187 available=393187 block_size=4096
after write blocks=393216 free=393186 available=393186 block_size=4096
PASS: actual guest root statfs and fstatfs
[process exited: 0]
```

The 393216 blocks equal the real configured 1536 MiB quota; a normal
4 KiB write reduced the reported capacity by one block. This is actual
Browser guest capacity evidence only, not a full Android/game admission.

### Optional Native visual system-confirmation checkpoint

The native GLES adapter can now capture the actual immersive-confirmation
window (`--qa-native-modal --window-finder ...`), notify the operator via a
hash-bound request, and wait for one reviewed guest tap. It requires the
normal focused Android immersive window, actual resumed game and 540×320
physical display, and rechecks all three before input. It is strictly opt-in,
with no automated image QA or guessed coordinates.

Two real SPD trials retained distinct artifacts. In
`shattered-angle-native-modal-review/`, the actual before PNG shows the
upright "Viewing full screen / GOT IT" dialog; the reviewed button center
in that specific current image mapped to guest [350,152]. The first host
command serializer mistakenly wrote a literal newline escape, so the guest
rejected the request before input. The serializer was corrected and a unit
assertion checks the exact command bytes. In the second actual trial
`shattered-angle-native-modal-review2/`, the game maintained a focused,
resumed, drawn activity throughout the admission observations; no modal
request was made and no touch issued. After the bounded 30-second
observation the actual capture is uniformly black, with neither the
system confirmation nor game UI. No related fatal was detected.
Independent per-run `qa-agent-review.json` files contain the actual PNG
hashes. This is evidence of a remaining native game-frame blocker without a
visible modal, not delivery of a successful tap or gameplay.

### Browser Mindustry on the actual capacity build

Full framework trial `browser-games-capacity/mindustry/` on the new
Browser WebGPU publish reached BOOT_READY after about 205 host seconds.
The genuine default guest MemTotal and /data filesystem capacity both
reported 1,572,864 KiB total, with 488,424 KiB used and 1,084,440 KiB
available before installation. Unmodified pm install returned Success,
and am start -W returned zero. Zygote started the real game process
1202; it loaded `libGLES_podish_webgpu.so`, then exited cleanly (0) before
the required same-snapshot focused/resumed/drawn activity. There is
no confirmed Mindustry renderer or EGL config error in this particular
Browser run; do not extrapolate the Native exact RGB888 error to it.
The separate KeyChain exception and stock DefaultDispatch fatal were
not the game's process. The reviewed final actual 540×320 canvas is
uniform pale grey, no game scene. Status BLOCKED_AT_LAUNCH, no input
or game FPS. Raw guest markers, console, host metrics and independent
capture review are retained.

Browser STK (`browser-games-capacity/stk/`) also reached framework
readiness (199 seconds), actual /data 1,572,864 KiB total with 1,073,668
KiB available, unmodified pm install Success (175 MiB APK), and am
start -W zero. The real game process subsequently produced guest
SDLTimer SIGILL (signal 4, PID 1122/TID 1193) as observed on Native
ANGLE too. Status FAIL_APP_CRASH, no host crash, no confirmed game
renderer in this Browser run. The actual final canvas is pale grey;
no game frame or input was verified. This is an observed normal app
failure, not a reproduction or investigation of any host runtime fault.

Browser Godot Squash GLES (`browser-games-capacity/godot-squash/`)
reached BOOT_READY (201 seconds) and actual install/start success.
The game loaded the guest WebGPU GLES library but a guest-process
fatal signal 11 (PID 1132, AudioTrack) was recorded before the renderer
guard or drawn/focused/resumed activity. The final 540×320 canvas
shows the Android launcher wallpaper and search widget. The explicit
game renderer and gameplay gates are not established. Status
FAIL_APP_CRASH; no host runtime failure was observed. No further fault
reproduction or analysis was performed.

Browser Unciv (`browser-games-capacity/unciv/`) installed and reached
the actual focused/resumed/drawn gate, sustained the 30-second diagnostic
observation and reported its own GLES2 ANGLE WebGPU renderer along
with managed mesh, texture and shader counts. Its actual final
540×320 Canvas capture is uniformly black. Independent screenshot review
is NO_GAME_FRAME; do not convert CAPTURES_PENDING_QA into gameplay PASS.
The install capacity was genuine (1,062,600 KiB available out of
1,572,864 KiB). No related fatal or host runtime failure was detected.

Browser TPS GLES (`tps-browser-capacity/`) reached the real framework
boot gate, with /data actual 1,572,864 KiB total and 1,100,364 KiB available
before installing the signed 466 MiB APK. The unmodified PackageInstaller
reported `INSTALL_FAILED_INSUFFICIENT_STORAGE`; its bounded 90-second
guest command also returned 124. Admission is BLOCKED_AT_INSTALL, no
activity start, no game frame (actual final canvas pale grey). Do not
infer from the pre-install bytes alone that PackageInstaller had sufficient
staging/extraction capacity or change the quota/check to force admission.

### Native Zink renewed capacity, orientation and surface diagnostics

All three actual new trials in `zink-games-capacity/` reached framework,
package install and am start gates, with the new native orientation
libraries and configured memory profile:

- SPD: drawn/focused/resumed and actual Zink GLES2, 30-second observation,
  no related fatal. Final screenshot is uniformly black, no immersive
  modal or visible game scene. Exact SurfaceView(BLAST)#101 latency
  history had 127 rows per before/after query, one identical nonzero
  desired-present timestamp, zero actual-present and ready timestamps.
- Mindustry: real game Java IllegalArgumentException at
  EGLImpl._eglCreateContext in Arc GLSurfaceView20 ContextFactory;
  FAIL_APP_CRASH before confirmed game renderer or frame. Actual final
  window pale grey. The existing guest Zink contract still only supports
  GLES2, and the app needs actual EGL config/context support.
- Unciv: drawn/focused/resumed, actual Zink Vulkan1.4 GLES2 Mesa25.0.7
  renderer and 30-second observation, no related fatal. **Real game UI
  visible** for the first-run language selection: upright blue rectangles,
  UK, France, Indonesia and Italy flags; all language/button text absent.
  Independent review PARTIAL_GAME_UI, visual QA fails, no approved game
  input or gameplay. Actual ActivityManager PID 1315 retained guest
  thread listings; procfs CPU fields appear aggregate, not trustworthy
  per-thread profiling. The actual SurfaceView(BLAST)#95 histories have
  127 rows per query, 4 desired timestamps, zero actual and ready.

Use `surface_latency.py` on the raw Native guest runner log to produce
a CSV with desired/actual/ready timestamp columns, and diagnostic-only
summary. Actual raw output is retained; no counts from refresh or
desired timestamps are used for gameplay FPS. Independent QA files have
the PNG hashes and actual observations.

### Native GLES2 text-component regressions

The actual Bionic headless `glyph-alpha` regression exercises ordinary
GL_ALPHA, GL_LUMINANCE_ALPHA and GL_RGBA texture definition/subimage,
indexed VBO draw, alpha blending and real readback. Both native ANGLE Metal
and Zink passed coverage RGB 0,128,255 for all three with GL_NO_ERROR;
the regular headless/direct-host and ANGLE ES3 checks also passed
(`glyph-alpha-angle.log`, `glyph-alpha-zink.log`).

Unciv 5.0.5 official source archive SHA-256
`dcd552d0ce90909378b770da208e0616df881f5c033410d1bea58bc4f8a2feb2`
([release](https://github.com/yairm210/Unciv/releases/tag/5.0.5))
uses Android Canvas text into an ARGB bitmap, RGBA byte conversion and
a mipmapped glyph atlas. A standalone app_process diagnostic was not a
normal Activity and encountered a guest Typeface initialization assertion;
that route was stopped without further fault investigation. Instead a
normal locally generated signed synthetic Activity used public Android
Bitmap/Canvas and GLES2 APIs. On actual Native Zink it passed
BOOT_READY/install/start, CPU bitmap 407 covered pixels / 3671 clear
pixels, big-endian direct ByteBuffer conversion and actual GLES2
mipmapped texture draw readback of 407 covered pixels. This is a
component regression, not game text or gameplay PASS. Raw artifacts
`bitmap-glyph-activity-zink/`, including APK hash, guest logs and
synthetic test key (external only). The test is reproducible using
`tests/gles/run-android-bitmap-glyph.py --help`.

The headless glyph test additionally draws a normal mixed sprite/font-atlas
indexed batch in one draw, two texture slots, sampler and float uniform
arrays, mipmap regeneration after a subimage upload and separate LOD
bias. Actual Zink and ANGLE returned blue (0,0,255) for the sprite and
glyph coverage (0,128,255), GL_NO_ERROR (`glyph-mixed-{zink,angle}.log`).
The small test does not establish the game's more complex font sequence.

The optional reviewed Native Unciv language checkpoint was attempted in a
separate fresh trial `unciv-zink-language-review/`. Its ordinary boot and
install succeeded, but bounded am start -W returned 124 before the
confirmed focused game. The real final window is black. There was no
language request, approval, or tap. This is a safe negative input guard
result, not proof of input delivery. The earlier partial game screen
remains a separate actual observation and is not yet reproducible.

## Current admission matrix (historical pre-fix snapshot)

For the end-of-round status, completeness assessment and follow-up priorities, see [the follow-up register](android13-game-compatibility-followup.md).

All five externally sourced games and both fixed local GLES demos have
legal pinned API33-compatible ARM64 APK preflight. The table distinguishes
a verified install from a working game. The original historical result
matrix above remains intact for its initial revision. The subsequent
artifact root is `/private/tmp/podish-game-hwui-debug.qswy0C/`.

| Game | Native ANGLE | Native Zink | Browser ANGLE WebGPU |
|---|---|---|---|
| SPD 3.3.8 | install + activity + actual GLES2; visual black or system modal | install + activity + actual GLES2; visual black | install; last actual run BLOCKED_AT_LAUNCH after app exited; earlier system modal |
| Mindustry 160.8 | FAIL_APP_CRASH: exact EGL config not available | FAIL_APP_CRASH: EGL context creation | BLOCKED_AT_LAUNCH: clean process exit |
| STK 1.5 | real disk storage install + renderer successful; guest SDLTimer SIGILL | NOT_RUN after observed same guest app fault on two other backends | real default capacity install; guest SDLTimer SIGILL |
| Luanti 5.18.1 | FAIL_APP_CRASH: app external directory null on stock vold fixture | NOT_RUN: same stock image lacks source-built vold storage fix | NOT_RUN: same stock-image storage prerequisite not verified |
| Godot Squash GLES | actual ES3 renderer and previous inverted game frame; orientation component fixed, later app lifecycle/guest failure before renderer | NOT_SUPPORTED: guest Zink GLES3 unavailable | FAIL_APP_CRASH: guest AudioTrack fatal before renderer |
| Unciv 5.0.5 | BLOCKED_AT_LAUNCH | actual partial language selector (flags visible, labels missing); retry launch timeout | actual GLES2 renderer and activity; visual black |
| Godot TPS GLES | actual ES3 renderer and activity, visual grey | NOT_SUPPORTED: guest Zink GLES3 unavailable | BLOCKED_AT_INSTALL: real default quota / insufficient staging storage |
| GRID Autosport | PENDING_LICENSE | PENDING_LICENSE | PENDING_LICENSE |

Native direct Vulkan remains BLOCKED_AT_HOST_RUNTIME from the prior
trusted Godot attempt; no further reproduction or diagnostic runs.
Other Native Vulkan games remain NOT_RUN on that closed path; STK's
built-in Vulkan code is not runtime verified. Browser direct Vulkan is
NOT_SUPPORTED, not WebGPU emulation of Vulkan.

**Zero games have established all gameplay gates.** In every case the
fixed-scene input, consecutive game frame times, pause/resume, save/
re-entry, exit, sound and comparable 15s warmup + 60s × 3 benchmark
remain not established; no game FPS is reported. Captured actual game
content is distinct from image QA success. The normal Android glyph
and EGL component regressions do not establish a correctly running game.

The next independent cut should establish a true ordinary Activity +
GLSurfaceView lifecycle and reproducible frame production/retirement/
presentation and ordinary input before attributing the common remaining
black-frame observations to a specific graphics or application cause.

## Standalone normal GLSurfaceView Activity regression

Rather than infer game frames from a screenshot or a privileged
app_process SurfaceControl test, `tests/gles/run-android-frame-lifecycle.py`
builds a fresh signed ordinary Activity APK, using public Android
GLSurfaceView and GLES2 APIs. The fixed 257×193 view is intentionally
distinct from the 540×320 display, making its actual host transfer logs
identifiable. A requested render loop draws 60 unique colors and
six-bit frame-number strips. Every app frame verifies actual GLES
readback and logs a monotonic timestamp at readback completion (before
GLSurfaceView's swap). The guest waits for exact foreground/focus
evidence, captures the final frame, performs the normal Android
touch at the app-reported current view center, captures the new
color/number, sends HOME, waits for actual pause/stop, re-enters the
same normal Activity, requires another 60 frames, and exits with BACK.
All steps are individually bounded. No app or framework power policy
is bypassed; the test Activity requests the normal foreground
KEEP_SCREEN_ON flag and the runner sends ordinary wake before reentry.

Actual first Native Zink trial `frame-lifecycle-zink/` on the stock
Android fixture achieved all 60 initial sequential GPU-readback
frames and the separate real touch frame. The host logged 61 unique
257×193 shared GPU transfers and 61 asynchronous transfer submissions,
and 164 whole-display GPU compositions (the latter include Android
UI). The actual app BLAST layer history had 60 desired timestamps
before touch and 61 afterwards; actual-present/ready fields were zero
and therefore unavailable, not a measured present FPS. The real
phase1 and touch screenshots have the correct background color
and frame-number strips when checked against each stage's actual
view location (`stage-pixel-review.json`). Touch delivered app DOWN
and UP (guest 269,168; app-local 128,96) and changed the rendered
color and sequence. Actual HOME caused onPause and onStop; ordinary
reentry produced onResume phase3 followed immediately by a sleep
pause, with no resumed frames. The complete lifecycle is blocked,
not PASS.

The next independent Native Zink trial with normal foreground screen-on
and wake (`frame-lifecycle-zink-awake/`) got three verified initial
readback frames and three real transfer submissions, then was paused
and stopped by the framework. The actual stock log shows SystemUI
binder death and KeyguardService disconnect, then
`wm_set_keyguard_shown`, TOP_SLEEPING and the app's
`wm_pause_activity ... sleep`. This is a genuine ordinary Activity
lifecycle interruption even with a normal screen-on flag, not evidence
of a GL draw defect or a reason to change lock/security semantics.
No further fault reproduction or diagnosis was attempted. The prior
60+1 render/actual-touch evidence remains valid but the end-to-end
lifecycle is not repeatably established.

Reproduce with `run-android-frame-lifecycle.py --help`, using the
same existing native fixture/CLI/backend/compositor and window finder.
External artifacts contain `app-frame-readback.csv`, raw engine
and app logs, app layer timestamp snapshots, actual capture hashes
and pixel QA. The current runner also saves a host event CSV with its
separate logger clock domain, final capture and explicit per-stage
lifecycle gates. No game FPS or continuous presented frame sequence is
inferred. Synthetic parser tests are separate:
`python3 -m unittest discover -s tests/gles -p test_frame_lifecycle.py`.

The independent Native ANGLE Metal run `frame-lifecycle-angle/` with
the normal foreground screen-on flag also installed/launched, produced
four consecutive actual GPU-readback frames and four real 257×193
transfer submissions. The end host image shows the earlier visible
barcode 3, not proof of all four completed presents. The same normal
framework event sequence occurred: stock SystemUI binder death,
keyguard shown, TOP_SLEEPING, then app pause reason sleep. The trial
was bounded and blocked at phase1. This confirms a common native
Activity interruption on both ANGLE and Zink without attributing it
to the GL backend. No host fault occurred. Further identical native
app runs should wait for a platform lifecycle stability fix.

The Browser adapter now supports a separate synthetic test hook, disabled
for the normal game runner. `run-android-frame-lifecycle-browser.py`
reuses the exact verified locally built Native test APK hash. In its
private copied publish only, a diagnostic hook timestamps actual WebGPU
display queue submissions and completion promises in the worker clock
domain; it does not change normal fence retirement. The synthetic guest
reports its current touch geometry, and the host can send one real
canvas pointer after the app is genuinely focused. Screenshots remain
actual canvas files, with the same synthetic pixel/number oracle.

Actual `frame-lifecycle-browser/` completed framework boot, install
and activity start. After the ordinary Activity was recreated it
reported its actual GLES2 ANGLE WebGPU context and 257×193
GLSurfaceView. The very first expected nonzero-color GLES readback
instead returned (0,0,0) with no GL error, causing the probe's own
explicit PROBE_FAIL. The final real canvas shows the synthetic app
title and black body, not correct frame content. The instrumented
display logged 122 whole-display queue submissions and 122 actual
queue completions; these do not prove any unique app frames.
No input or pause/resume acceptance ran. This points to a distinct
normal readback contract gap: the Browser GLES transport currently
does not marshal glReadPixels output, and its ANGLE export selection
omits that entry point. It is not a host fault or proof of the same
native lifecycle interruption.

### Browser ordinary GLES color readback repair

The normal GLSurfaceView probe's initial readback failure was explained
by a missing transport command: glReadPixels was not in the Browser
ANGLE export catalog or output marshalling. The repair adds the actual
ANGLE export, bounded client-memory color staging, pack alignment and
GLES3 row/skip semantics, and copies real bytes back to the guest.
Unused destination padding remains unchanged. A normal GLES3 PBO
readback trial revealed the pinned backend's unimplemented pack-buffer
operation; subsequent runs explicitly return a truthful GL error before
that backend path. Depth/stencil readback is likewise not claimed.
No host fault occurred or was investigated.

Actual relinked ANGLE and current diagnostic Browser publish succeeded;
`readback-client-final.log` verified genuine GLES2 RGBA bytes and
padding plus client-array/EBO regression; `readback-es3-final.log`
verified real GLES3 pack skips, explicitly unsupported pack-buffer
request without buffer mutation, queue fences and actual draw/display.
`readback-window-final.log` verified the existing real dynamic
Android GLES3 EGL window's four GPU-only submissions. The real
full-framework GLSurfaceView acceptance remains separate.

On the same exact locally generated Activity APK, the complete Browser
readback-repair trial `frame-lifecycle-browser-readback/` reached 60
consecutive correct app GPU-readback colors with strictly monotonic
completion timestamps. The actual app BLAST SurfaceFlinger history
contains 60 desired, 60 real actual-present and 60 ready timestamp
rows; there are 59 distinct actual-present times, so do not count
all rows as unique presented frames. Despite that producer and
SurfaceFlinger progress, the actual 540×320 canvas shows the synthetic
title/navigation UI but the entire expected GL view is black. Its
central RGB and six-bit expected frame number both fail mechanical
QA. The whole-display queue recorded 195 actual submissions and 195
GPU completions, not distinct application frames. The single actual
Browser canvas click at the current app-provided guest target (269,168)
was issued, but no app DOWN/UP receipt was established and the bounded
TOUCH_DELIVERY gate failed. No further input or pause/resume was run.
The final logcat snapshot was empty, so the extraction now preserves
the earlier actual phase snapshot; `summary-reanalyzed.json` and
`app-frame-readback-reanalyzed.csv` retain the 60 verified rows without
changing the original trial artifacts. This is a specific remaining
producer-to-final-composition content blocker, not a failure to execute
the GL draw or a gameplay benchmark.

The new ordinary Browser shared-image component test
(`shared-image-probe.log`, `shared-image-probe.png`) isolates rendering
into a real source GPU surface and sampling the same cached EGLImage
in an independent GLES3 external-texture reader context, with normal
queue fences. Both actual producer/reader colors matched 24,180,72 and
220,56,144; the final real canvas shows the second pink reader color.
This component passes; it does not explain the full Android
SurfaceView layer's black final composition, which needs actual layer/
input state evidence rather than an arbitrary EGLImage workaround.

The targeted full-framework state trial
`frame-lifecycle-browser-layer-state/` then captured exact app layer
and input state. It genuinely completed the synthetic Activity's
60+1+60 consecutive GPU-readback sequence, normal Home pause/stop,
foreground/resume and Back/Destroy with guest COMPLETE. The actual
Browser canvas click was not received; a separately labeled normal
Android input control at the same still-confirmed current app-view
target delivered DOWN/UP and produced the touch frame. This is
successful app-side Android input handling, **not** Browser pointer
delivery or full acceptance. All actual GL-view canvas checkpoints
remain black. The display's actual whole-target queue recorded
474 submissions and 474 completions. App layer history snapshots
contain 60, 61, and 59 actual-present rows at the three render
checkpoints; these finite histories are not deduplicated canvas
frame rates.

Actual SurfaceFlinger state shows the app SurfaceView BLAST active
257×193 buffer, visible region [141,72,398,265] and CLIENT
composition. Its parent app window is PREMULTIPLIED, with the
transparent-region hint covering this same hole and the visible
nontransparent parent region excluding it. The actual app is the
focused/touchable InputDispatcher window; the standalone SurfaceView
has no separate input channel as expected. The normal direct Android
input succeeds, so do not blame the game's touch handling or blindly
retap a game screen. Raw SF_STATE and INPUT_STATE lines are in the
guest markers. The actual final screenshots and QA hashes remain
independent evidence.

### Actual Browser input-device fixture prerequisite

The read-only full-framework `browser-input-inventory/` preflight did
not install or inject input. It confirmed the actual stock redroid
init executed `rm -rf /dev/input` successfully, the later directory
was empty and getevent found no physical input device. Actual Android
EventHub and InputReader had only the virtual keyboard. This explains
the prior real canvas click's missing Android touch receipt without
changing the app or input permissions.

The repository already contains the reviewed redroid
`0007-preserve-podish-input-devices.patch` (be2cfc25), but the older
prepared Browser fixture predated it. The new
`tests/android/prepare-browser-input-image.py` applies that exact
textual source patch to the actual indexed
`/vendor/etc/init/redroid.common.rc` bytes, then appends only the
patched rc to a separate immutable prepared image. There are no
invented device nodes, permission changes or edits to the base.
Unlike a compiled service patch, this is the real init text
consumed by Android. Actual preparation in
`browser-input-patched-image2/` recorded source blob/patch hashes,
original init SHA256 `1411b09e0b278f97fa097e29141c6c3907f0957c5662817dbb8e0a3806483e9c`,
new init SHA256 `9d8270b9be6ac050bf8bd3c25851fccb3e5ad6ced8f3ad5d3f45cfdc782f2951`.
The new image's actual framework input discovery and canvas touch
still need runtime verification.

The actual patched Browser `browser-input-inventory-patched/` preflight
now reports a real `/dev/input/event2` Podish Touchscreen, BTN_TOUCH and
ABS_X/Y events, EventHub device class TOUCH enabled, and InputReader
Device 2 with TOUCHSCREEN source and DIRECT mapping. Its actual
display ranges are X 0..539 and Y 0..319, raw axes 0..32767. This is
the expected normal device-discovery change from the real rc patch,
not yet a delivered application touch. The separate actual
`frame-lifecycle-browser-input-patched/` run achieved 60 correct
GPU readback frames but failed the bounded PHASE1_FOCUS gate; no
canvas or guest tap was delivered, so no input PASS is claimed.

### Actual simultaneous below-window and on-top SurfaceView control

The independent synthetic APK in
`tests/gles/AndroidSurfaceOrderProbe.java` uses ordinary Android
GLSurfaceView APIs; one view has default layer order, the other is
explicitly above its parent window. Its normal Android Button is
separate from both GPU views. This is a diagnostic control and not
a game workaround.

```sh
python3 tests/gles/run-android-surface-order-browser.py \
  --out /tmp/new-surface-order-run --sdk "$HOME/Library/Android/sdk" \
  --wwwroot "$BROWSER_PUBLISH" --base-image "$PATCHED_BROWSER_IMAGE" \
  --chrome "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
```

Actual `browser-surface-order/` on the patched input fixture above
reached framework ready (190s), install success (210s), two real
ANGLE WebGPU renderers and correct GPU readbacks for both colors.
The default 173×129 view at [81,128] emitted (37,173,91), but the
actual canvas center was (0,0,0). The above-window 181×131 view at
[278,127] emitted (220,56,144), and its actual canvas center was
exactly (220,56,144). SF imported both real GPU buffers and targeted
their EGLImages. The parent window still has PREMULTIPLIED blend
and an actual transparent-region hint covering the below view;
the two views have NONE blend. Raw per-buffer creation, readback
and image import/target markers are in console.log, real SF layers
and guest geometry in guest-markers.log. This isolates a normal
layer-order / parent transparency composition difference, not a
general inability to present the application's shared GPU images.
It does not yet establish which implementation is wrong.

The same run independently demonstrated **actual canvas input** on
this patched fixture: current app focus and 540×320 geometry gated
a single normal canvas click at the real Button target (270,103).
Actual guest DOWN, UP and CLICK markers followed, and touched.png
shows TOUCH RECEIVED with the visible pink view. No guest input
fallback was used. The default-layer black view is still a failed
visual gate, so the diagnostic is not an overall PASS and does not
establish a game's playability. Original summary.json records raw
gates; summary-reanalyzed.json explicitly classifies them as
BLOCKED_OR_FAILED. Both captures are saved and hashed without any
model invocation by the runner.

Optional `--sample-layer-colors` repeats this *synthetic* normal
Activity with a distinctive solid root background RGB(19,43,79)
and a separate test-only WebGPU color measurement. For the actual
known 540×320 source geometry, it copies six legal single pixels
from candidate textures on normal SF image imports, at most six
samples per texture, including background control, both view
centers and reversed Y controls. Only opaque matching background
controls identify tagged candidates; the script records actual
geometry and raw RGBA separately. This is not performance sampling
or a change to production presentation.

The actual `browser-surface-order-layer-colors/` run repeated both
correct GPU producer readbacks and actual canvas Button delivery.
The default-layer canvas center now exactly matches the parent
background tag (19,43,79), not the producer's green. The on-top
canvas center is still the correct pink. In actual GPU imported
full-size candidates 44, 48 and 49, settled samples have tag
RGBA(19,43,79,255) at all six coordinates, including the below-view
center in either Y orientation. Other full-size candidates 1/2
have the same tag in the below region but actual pink in the above
region, consistent with a composed target. The distinct tagged
source candidates do not contain a transparent hole: the missing
hole is already evident in the imported source content, not only
in the final canvas. The buffer IDs are host IDs, not guest
SurfaceFlinger layer IDs; do not claim a one-to-one handle mapping.
Actual `layer-color-samples.json` is the offline parser output
from the unmodified raw console and `summary-reanalyzed.json`
keeps the result BLOCKED_OR_FAILED. The precise HWUI/GL operation
responsible remains to be established.

The follow-up ordinary GLES shared-image component control extended
the existing transparent-clear frame with a fourth frame. The
producer starts from a fully opaque image, draws a regular triangle
clipped to the left half with
`glBlendFuncSeparate(GL_ZERO,GL_ZERO,GL_ZERO,GL_ZERO)`, and verifies
its actual RGBA becomes zero there. An independent GLES3 reader
samples the source over blue with premultiplied blending. Actual
`shared-image-blend-clear.log` reports all four frames, both real
transparent holes, both independent reader transparency checks and
process exit 0; `shared-image-blend-clear.png` is the canvas capture.
The usual basic draw-based PorterDuff CLEAR operation therefore
works in this component too. The full Activity HWUI hole failure
cannot yet be attributed to generic GLES zero-factor blending.

A separate optional `--canvas-clear-control` (requires
`--sample-layer-colors`) adds two ordinary public Canvas draws away
from either SurfaceView: a left CLEAR rectangle and a right
transparent SRC rectangle. The actual `browser-surface-order-canvas-clear/`
confirmed `CANVAS_CLEAR hw=true root=0,54 size=540,230`; both target
coordinates are interior points of their corresponding rectangles.
Of 23 GPU sample sets, 20 matched the synthetic background tag.
Settled source candidates 33/37/38 have opaque tag at the CLEAR
coordinate (27,224), transparent RGBA(0,0,0,0) at SRC coordinate
(513,224), and opaque tag at both reversed-Y controls. The normal
default-layer hole is also opaque, while the on-top view and actual
Button input still work. This isolates a CLEAR-specific HWUI
rendering difference within the same actual surface, not a general
loss of alpha, and does not change any game or substitute SRC as a
workaround. Raw capture and parsed evidence are in console.log,
layer-color-samples.json and summary.json; overall remains
BLOCKED_OR_FAILED.

### Optional WebGPU Inspector capture (isolated synthetic debug only)

The official [manual injection guide](https://github.com/brendan-duncan/webgpu_inspector/blob/8217806e2555a032b677f7d0061870246c8c6d89/docs/manual_injection.md)
describes module-worker injection and the Local Capture API. Pin the
MIT-licensed official bundle to commit
`8217806e2555a032b677f7d0061870246c8c6d89` (tool 1.9.0), with exact
SHA256 `1dd91af6fc37c88f3eaa931159a77a5b4881a9b04b20b80be418c2f65af3494c`.
No Inspector source, bundle or dependency is included in production
or committed to the repository.

```sh
curl -fL \
  https://raw.githubusercontent.com/brendan-duncan/webgpu_inspector/8217806e2555a032b677f7d0061870246c8c6d89/extensions/chrome/webgpu_inspector.js \
  -o /tmp/webgpu_inspector.js
python3 tests/gles/run-webgpu-inspector-smoke.py \
  --out /tmp/new-inspector-smoke --wwwroot "$BROWSER_PUBLISH" \
  --bundle /tmp/webgpu_inspector.js \
  --chrome "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
```

The smoke uses the actual copied ANGLE module worker, initializes
Inspector before any device creation, then performs one ordinary
96×64 triangle draw with the real display bridge and captures one
present. Inspector posts instrumentation messages during initialization;
the diagnostic copy filters the worker handshake for its actual
boolean ready reply. This corrects the initial smoke's false not-ready
result, without modifying production code. The worker uses
saveCaptureData(download:false) and captureStreamToBlob to send the
binary WGPUCAP file to a bounded one-shot localhost receiver.
Actual `webgpu-inspector-worker-smoke-final/` saved a 158000-byte
capture (SHA256 `22f059f9c78250c0f0d37b06f3503986fbcb59acc5063ad43c977f76899d776c`)
with 51 commands, 27 objects, 3 render passes, 2 draws, 2 submits,
zero reported validation errors and exact expected canvas colors.
Evidences: target.wgpuc, summary.json, canvas.png, console.log, config.json.
The capture is not a timing benchmark.

For the full fresh synthetic Canvas CLEAR/SRC/SurfaceView control,
add `--inspector-bundle /tmp/webgpu_inspector.js` to the
`run-android-surface-order-browser.py --sample-layer-colors
--canvas-clear-control` invocation. The isolated copy labels actual
GPU textures with host buffer ID and dimensions; begin capture on
first synthetic view-sized allocation, stop at at most four
whole-canvas presents or a 10-second deadline, and cap individual
resource captures and the total output. Save the separate actual
screenshots and raw metadata; do not turn on Inspector for game
benchmarks. The receiver is opt-in only; no remote upload.

The first full capture `browser-surface-order-inspector/target.wgpuc`
was saved successfully (2,397,320 bytes), and both real GPU
producers, the actual canvas input, and the same CLEAR/SRC split
were observed. The actual capture contained only 17 recorded
commands and one earlier canvas render pass, not the desired HWUI
render pass. Inspector's pinned `src/webgpu_inspector.js` implements
an automatic inferred frame-end after a queue submit in a
message-driven worker, which can stop a single Local Capture pair
before the intended series of guest messages completes. It also
records 810 garbage-collection lifetime advisories (777 buffers,
33 textures) accumulated since initialization; these are not
evidence of actual WebGPU shader validation failures in the target
pass. This capture is insufficient to identify the CLEAR pipeline.

Offline analysis is available without loading any remote tool:
```sh
python3 tests/gles/analyze-webgpu-inspector.py /tmp/run/target.wgpuc \
  --out /tmp/run/analysis.json
```
It resolves actual attachment and sampled texture IDs, draw
pipeline blend/write mask, viewport/scissor and load/store state,
and decodes a few known synthetic RGBA points from WGPUCAP v1
payloads using the documented 8-byte alignment and WebGPU padded
row pitch. Its real 96×64 smoke analysis separately reads both the
source texture and canvas colors correctly. Inspector pass-data IDs
are preserved as supplied, not assumed equal to command indices.

A single bounded recovery using the documented multiple local
begin/end pairs is available as `--inspector-rearm` (only with the
Inspector bundle and synthetic control flags). It re-arms only
ordinary draw/clear/fence/present calls, limits pairs to 256 and
ends after two final presents once both test-sized source buffers
have been imported, or the same 10-second deadline.

Actual `browser-surface-order-inspector-rearm/` saved a 12,233,504-byte
capture with 715 commands, 45 passes and 34 draws. The offline
analyzer preserves pass order even when Inspector reuses encoder
and command IDs between Local Capture pairs; see
`analysis-all-passes.json`. A captured tagged source
`Podish buffer 33 540x320` maps to actual RGBA samples; draw ordinal
379 uses pipeline 2023, load/store, full color write mask 15, ZERO
source and destination factors for both alpha and color. Its actual
captured float2 vertex data (payload 81, triangle-strip first 287)
is [(12,204),(12,244),(42,204),(42,244)] — the exact explicit
CLEAR rectangle. Draw ordinal 393 uses pipeline 2031 with no
blend and payload 85, first 291, at [(498,204),(498,244),
(528,204),(528,244)], the exact transparent SRC control. Both
use the same orthographic RT adjust. No inference from a label
alone is needed. A separate captured tagged source sample contains
both zero-alpha explicit rectangles, whereas the default view
center remains tag-colored. Other snapshots have different CLEAR
content.

**Capture perturbation:** unlike the clean control, the re-arm
run's first below producer readback returned zero before later
correct readback. The guest correctly stopped at PRODUCER and
no input was sent. Inspector reports 650 GC advisories and one
actual buffer-used-after-destroy validation message during this
instrumented run. This is NOT normal gameplay evidence, is not
used to diagnose or reproduce the validation fault, and cannot
prove the production CLEAR root cause. No further Inspector
runtime retries are planned. The bounded capture has established
the intended pass state and geometry; normal uninstrumented
component tests remain the appropriate next step.

A clean (no Inspector) ordinary GLES3 component uses a single
interleaved 12-byte vertex VBO with float2 coordinates and
normalized RGBA8 color, three nonzero-first triangle-strip draws,
and no intermediate readback. It starts with the same opaque
tag, erases a left rectangle with zero-factor blending, replaces a
right rectangle with transparent SRC, and draws a separate green
rectangle. The actual `batched-clear.log` returned CLEAR and SRC
(0,0,0,0), CENTER (37,173,91,255), OUTSIDE (19,43,79,255) with GL
error zero, real GPU fence/presentation and process exit zero.
`batched-clear.png` is actual canvas. Thus this basic ordinary
interleaved/nonzero-first batch shape works outside the full
HWUI path. It does not establish normal Activity or game PASS.

The follow-up uninstrumented batch draws a second scene with a
new background (48,79,113) and no writer readback before the
actual producer fence. A new independent GLES3 EGLImage external
reader samples the shared source. Actual
`batched-clear-fence-vbo.log` returned both transparent rectangles,
the correct green center and the changed background, GL error
zero and process exit zero; `batched-clear-fence-vbo.png` is the
actual reader's presented canvas. Basic producer fence/readback
ordering is therefore not the common failure in this component.

An initial incidental ordinary GLSL reader shader used
`gl_VertexID << 1`; the pinned WGSL translator produced an invalid
signed shift-count operand, rejected by WebGPU. The raw
`batched-clear-fence.log` preserves that separate functional
shader-translation failure. The final source uses the same
previously verified VBO sampling shader, so the test isolates the
intended shared-image contract; no claim that the unrelated
shift translator limitation is fixed.

### Independent Browser WGSL signed shift-count compatibility fix

The separate normal shader failure above is reproducible with
`tests/android/generated-gles-shift-probe.c`, which exercises a
standard gl_VertexID full-screen triangle, signed and unsigned
scalar/vector shifts, scalar-to-vector shift counts, and compound
assignment (including expression form) with ordinary uniform
counts. The original real Browser backend
(`shift-probe-before.log`) rejected WGSL i32/i32 shift and compound
shift operands and returned zero pixels. GLSL permits signed shift
counts; WGSL requires unsigned counts of the appropriate shape.
The fixed ANGLE source patch
`0016-lower-wgsl-unsigned-shift-counts.patch` normalizes the RHS
before the existing mixed-type lowering (including unsigned vector
splat where needed); it preserves the left operand type and
operation. It is included in the standard WebGPU Wasm build.

Actual independent recompilation of that translator source and
relink with the pinned ANGLE 3a08fe158c95 object graph (no shared
source modification) produced Wasm SHA256
`2cd8aefd2cd5c8afc24d43847d1d1b3ecdc61005a1c4d1be1d540a51d08bcdc1`.
The same APK-free Bionic probe in the new private publish returned
SHIFT_PIXEL(37,173,91,255), GL error zero and process exit zero
(`shift-probe-after.log/png`). Actual GLES2 client arrays and
readback, GLES3 pack row/skip/fences, Android GLES3 four GPU-only
window frames, and fenced shared batch regression also passed
in `browser-shift-source/*.log/png`. This is a genuine independent
GLSL compatibility repair, not a fix for the below-window
SurfaceView failure.

### Bounded uninstrumented GL state trace

The optional `--trace-gl-state` (synthetic Canvas CLEAR/SRC control,
no Inspector) records at most 6000 selected ordinary GL calls on
full-window buffers after a test view allocation, without guest
pointer/payload logging. Actual `browser-surface-order-gl-state/`
using the shift-fixed publish produced 583 trace events, correct
both producer colors and actual Button input, with the default
view and CLEAR rectangle still failing. In the actual app HWUI
context 7, early buffers 44 and 48 use program 13,
`glBlendFunc(0,0)`, float2 + normalized RGBA8 stride 12 and
`glDrawArrays(GL_TRIANGLE_STRIP,287,4)` for the explicit CLEAR.
The corresponding early (non-tagged) source sample 48 has both
explicit rectangles transparent. The later actual tagged parent
candidate 49 uses the same program and zero blend but issues
`glDrawElements(GL_TRIANGLES,12,GL_UNSIGNED_SHORT)` for the
two CLEAR rectangles (trace n124–176 and repeat n298 onward).
The actual tagged samples remain opaque at the default view and
explicit CLEAR, whereas transparent SRC still works. This is a
specific normal indexed-versus-nonindexed HWUI batch difference;
it is not proof of an underlying indexed draw bug until a separate
controlled normal test confirms it.

The controlled normal batch now includes two indexed CLEAR quads
in the second scene: ordinary GL_UNSIGNED_SHORT EBO subrange,
interleaved float2/RGBA8 VBO subrange, streaming BufferData/SubData
and `glBlendFunc(GL_ZERO,GL_ZERO)`, followed by separate
nonindexed transparent SRC and green controls. No writer
readback precedes the real producer fence. Actual
`indexed-clear-image-control.log/png` confirms both indexed holes
zero RGBA, green center, changed background, and the asymmetric
SRC control at the expected top-row-first external-image
orientation (opposite control remains background). GL error zero
and exit zero. The initial `indexed-clear.log` already had
correct both indexed holes but sampled SRC at the opposite Y.
This component therefore does not establish a generic indexed
quad failure; real HWUI geometry/state differences remain.

An additional bounded `--trace-clear-geometry` opt-in decodes a
few ordinary zero-blend draw vertices and indices from already
staged, actually initialized test-buffer uploads. It does not
dereference guest pointers, copy private data or alter GPU calls;
the fresh synthetic run keeps bounded per-context upload state
and records only the float2 coordinates of small relevant draws.
Actual `browser-surface-order-clear-geometry/` confirmed program
13's indexed draw in app context 6 against host buffer candidates
35/30/34: indices [0,1,2,2,1,3,4,5,6,6,5,7], actual positions
[(81,128),(81,257),(254,128),(254,128),(81,257),(254,257),
(12,204),(12,244),(42,204),(42,204),(12,244),(42,244)].
These are exactly the two expected synthetic geometry rectangles,
not missing or incorrect source vertices. Actual tagged source
35/30 samples still have opaque tag at both CLEAR positions and
zero alpha at the SRC position. Early nonindexed program 13 draws
have the correct explicit CLEAR geometry and transparent pixel.
Both real producers and real Button input completed, overall
default view visual gate still fails. This excludes incorrect
guest-provided source geometry in that particular captured batch;
it does not establish why the normal backend output is wrong.

Separately the ordinary indexed component also passes with legal
float-aligned VBO upload and attribute offsets that are not
multiples of the interleaved 12-byte stride
(`indexed-clear-mixed-offset.log/png`, all actual prior pixel
checks unchanged, process exit zero).

### Fixed: newly active vertex-buffer slots across WebGPU pipeline changes

Direct diagnosis, rather than more component combinations, established
the root of the normal below-window CLEAR failure. The private
`browser-clear-backend-trace/` diagnostic Wasm adds bounded logs to
the real ANGLE backend (no Inspector). The actual
`browser-surface-order-native-trace/` run shows GPU-read EBO indices
0,1,2,2,1,3,4,5,6,6,5,7, index range start 0/count 8, correct
float2 streaming vertices at actual VBO base 48, and actual indexed
draw count 12/first 0 on the 540×320 viewport. The clear geometry
was correct on both sides of the bridge.

The separate bounded natural-submit diagnostic
`browser-surface-order-natural-queue-no-query/` associates real
parent texture 38, context 6 and actual WebGPU render pass 2.
It contains the intended indexed CLEAR draw (12 indices, zero
source/destination factors for both color and alpha, write mask
15, load/store), immediately followed by a normal indexed draw
of 288 indices with a different pipeline requiring vertex slots
0,1,2. The recorded real render pass has bindings for 0 and 1
but not 2. WebGPU explicitly reports "Vertex buffer slot 2
required ... was not set" while encoding DrawIndexed(288), then
rejects the command buffer. The actual four-point GPU copies
after the existing natural submissions show that neither CLEAR
pixel becomes transparent; the later independent transparent
SRC draw succeeds. This is not a SurfaceFlinger blend error.
The same validation error occurs in older actual non-Inspector
runs (16–60 raw messages, including duplicate API reports),
independently of these diagnostic hooks. An initial natural
trace optional GL uniform-query hook was unavailable in that
Wasm export and skipped a draw; that contaminated run is
retained separately and not used as causal evidence.

In the pinned ANGLE implementation, vertex-array dirty tracking
filters by the *previous* pipeline's active attribute mask.
`ContextWgpu::handleDirtyRenderPipelineDesc` updates the mask
when the executable changes but did not mark newly active slots
to be rebound in an existing render pass. Patch
`0017-rebind-new-active-vertex-slots.patch` preserves dirty
currently active slots, adds newly active slots, and schedules
the actual vertex-buffer binding handler. It does not alter
capabilities, blend state, surface ordering, or game code.

The actual separately linked fixed module (without native debug
logs or Inspector) has Wasm SHA256
`216c893f13dba0a6d5c24a240ad922bf985360c2997c2b80e48e3bdbe27ec69a`.
Actual full Android `browser-surface-order-slot-fix/` completed
with status PASS and real canvas Button DOWN/UP/CLICK. The
parent candidates 40/41 now contain RGBA(0,0,0,0) at the
default SurfaceView hole and explicit CLEAR (as well as SRC),
with the correct opaque background controls. The actual final
composition has exact green (37,173,91) and pink (220,56,144)
view centers; touched.png shows both real layers and the normal
Button text. The prior missing-slot validation error is absent.
One different ordinary index-buffer binding validation error
was observed during startup and remains a separate issue; do
not infer zero validation errors or game acceptance from this
synthetic visual PASS. This before/after is a real fix of the
default layer-order blocker. Existing actual shift, GLES2
client-array/readback, GLES3 pack/fence, four Android GPU-only
window frames and indexed clear mix-offset regressions all
passed with the new module (`browser-clear-slot-fix/*.log/png`).

### Independent normal deferred EBO binding fix

The fixed dual-view run exposed one separate ordinary WebGPU
"Index buffer was not set" validation message. In the pinned
ANGLE `setupDraw`, the nonindexed draw path explicitly intends
to preserve a deferred index-buffer dirty bit, but previously
reset that bit and then reset all dirty bits. Patch
`0018-preserve-deferred-index-binding.patch` resets handled bits
first, then sets the deferred index-binding bit for the next
indexed draw.

The focused normal
`tests/android/generated-gles-index-binding-probe.c` keeps the
same EBO and ushort index type bound across a legitimate pass
boundary; the next pass draws a green nonindexed quad followed
by a pink indexed quad. On the actual prior 0017 module
(`index-binding-before.log`) WebGPU rejects the missing EBO and
both expected colors fail. On the actual 0018 module, both
pixels are exact (37,173,91,255) and (220,56,144,255), GL error
zero, process exit zero and actual canvas capture
(`index-binding-after.log/png`). The independently linked
module SHA256 is
`26798850c38dac1bdb54f64fb81f832b275fc51e60a06f396cb84a2d71f47c64`.
The five existing real Browser graphics regressions also pass
(`browser-index-dirty-fix/*.log/png`). This is a separate
functional state repair, not a change to the verified 0017
SurfaceView root cause.

### Post-fix actual lifecycle and first real game visual evidence

With both WebGPU state repairs and the actual patched touchscreen
fixture, the same normal Activity run
`frame-lifecycle-browser-fixed-slots-index/` now has real 60+1
consecutive monotonic producer GPU readback frames, exact expected
visible host center color and barcode at both phase1 and touch
checkpoints, and true Browser canvas DOWN/UP receipt. No guest
input fallback was used. SurfaceFlinger finite layer histories
contain 60 and 61 real actual-present rows; the whole-target
WebGPU diagnostic has 226 submits and 226 completions (not game
FPS). Neither the old missing-vertex-slot nor missing-index
validation error appears. Normal HOME was attempted; the bounded
guest PAUSE/STOP gate failed, so phase3/reentry/exit is not
established and overall lifecycle remains BLOCKED_OR_FAILED.
Do not repeat this blocked platform lifecycle path indefinitely.

The first real SPD fixed-publish trial
`shattered-browser-fixed-scene/` used the pinned official signed
3.3.8 APK, real framework ready, actual package install and
`am start -W` success. Manually reviewed actual
`end-admission.png` is now the identifiable Shattered Pixel
Dungeon title, intro text and Enter the Dungeon button, not a
black/boot screenshot. The actual SF renderer is ANGLE WebGPU,
and the actual application's SurfaceView exists; the game's
own GL renderer string is not independently reported by this
trial. Android's actual ImmersiveModeConfirmation still owns
window focus, the hierarchy query did not return a usable XML,
and the dimmed capture has no identifiable OK button. No touch
was sent. Status BLOCKED_AT_SYSTEM_DIALOG, visual entry-screen
gate verified only; no Warrior scene or gameplay/FPS claim.
Actual manual-qa-review.json is separate from the default
capture-only runner.

A second fresh actual SPD run
`shattered-browser-fixed-visual-modal/` reproduced the same
visible real entry screen and focused Android confirmation.
The hierarchy command returned, but the filtered exact
android:id/ok result was empty (system-modal.xml); the saved
actual final image still contains no identifiable system button.
No click was sent; stop this unchanged blocker rather than
repeat it. The opt-in scene runner handles both unavailable or
empty exact hierarchy results by permitting review of the
*current* screenshot only when the named normal confirmation
owns focus and the real game is resumed/drawn. No blind tap,
no secure settings change, and at most one reviewed modal
touch per run. The existing default admission runner is
unchanged.

For a manually reviewed normal game scene smoke:
```sh
python3 tests/android/games/run-browser-scene.py --game shattered \
  --out /tmp/new-spd-scene --apk "$PINNED_APK" --build-tools "$ANDROID_BUILD_TOOLS" \
  --wwwroot "$FIXED_BROWSER_PUBLISH" --base-image "$PATCHED_BROWSER_IMAGE" \
  --chrome "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"
```
Only the approved pinned GLES APKs are accepted. Each eligible
current focused/resumed/drawn scene (or the exact ordinary
system confirmation when mechanical selection failed) produces
a screenshot and `scene-NN.request.json`. A reviewing operator
can create the exact request plus `action:"tap"`, a descriptive
`description`, guest `tap:[x,y]` and `target_box:[left,top,right,bottom]`
in `scene-NN.approval.json`. The target must lie in the actual
540×320 capture, and the target rectangle's pixels are checked
again in the fresh before-action capture. Changed targets are
not clicked. The operator may also finish with
`action:"finish"` and a descriptive review, without input.
Actual requests, screenshot hashes and action evidence are saved;
the runner does not itself use a model or declare game or
benchmark success. A fresh randomly generated scene is smoke
only unless fixed seed/save and the complete scenario are
independently established.

### Explicit disposable CTS fullscreen-tutorial initialization

For tests intentionally using the Android CTS setup convention,
`run-browser-scene.py --cts-immersive-confirmed` opts into only
the one-time immersive-navigation education setting. The official
[AOSP CTS rule at 0c55e5e18](https://android.googlesource.com/platform/cts.git/+/0c55e5e18e604b0b890dc73e2d63a0cd6f2b1159%5E%21/)
pre-confirms that tutorial for its test session. Before installing
the game, after framework/user readiness, the disposable Browser
guest reads the original user-0 value, writes only
`immersive_mode_confirmations=confirmed`, and reads it back.
The runner records original, requested and observed values and
refuses to proceed if the write/readback gate fails. Its restore
policy is to discard the entire isolated Browser guest trial; no
base image, production/default configuration, credentials,
permissions, or any other dialogs are changed. The default
flag remains false.

The unrelated real Unciv fixed-publish trial
`unciv-browser-fixed-scene/` installed and started successfully
but the actual focused window repeatedly remained
`Application Error: com.android.keychain` while the Unciv Activity
was resumed/drawn. The actual end screenshot was black apart
from navigation. Status BLOCKED_AT_LAUNCH, no touch or game visual
PASS, not a game-specific crash conclusion. This CTS tutorial
option does not alter or dismiss that unrelated system error.

The actual fresh SPD CTS trial `shattered-browser-cts-scene/`
used the opt-in flag on the same fixed Browser publish and pinned
signed APK. Its bounded execution finished normally with the
runner's unsuccessful admission exit (1):

* Framework ready at T+213.671 s, original setting read as the
  empty string, requested value `confirmed`, actual readback
  `confirmed`, initialization gate ready and restore policy
  `discard_disposable_trial` in `guest-markers.log`.
* Install and activity start returned 0 (T+269.118 and T+365.924 s).
  The game's Activity was reported resumed, visible and drawn.
  The focused window was instead `Application Error:
  com.android.keychain` throughout the bounded scene admission,
  including T+556.085 s. No immersive tutorial focus was observed
  in these post-start checks.
* Final host canvas capture (T+564.139 s, 540×320) in
  `end-admission.png`, SHA256
  `2a0425732f81840be5dac32ce90d4f755376fee4ecf8460625fd8f5ae3fc83ca`,
  visibly contains the dimmed SPD title, introduction and Enter
  the Dungeon button. No identifiable error-dialog button is
  visible. The separate `manual-qa-review.json` documents the
  visual entry-screen gate only.
* `summary.json`: BLOCKED_AT_LAUNCH, scene NOT_RUN, no input,
  compatibility false, performance N/A. The runner did not
  dismiss the unrelated error, and no other settings were
  changed by the CTS setup.

This establishes that the explicit test-only tutorial preparation
works; it does not establish gameplay. SPD and Unciv now share the
observed platform window-focus blocker on this fixed Browser
fixture. Further post-fix games on the unchanged fixture remain
NOT_RUN rather than being labeled incompatible. A healthy
ordinary framework/focus gate is required before further scene
actions or benchmark sampling.
