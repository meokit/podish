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
There is no gameplay FPS or compatibility PASS.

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
