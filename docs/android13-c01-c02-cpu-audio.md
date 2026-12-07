# Android 13 C01/C02 CPU and audio follow-up

Base: `b44e29e6`. C01 (STK) and C02 (Godot Squash Compatibility) are
separate admission cases. This work does not change APKs, Android patches,
graphics, storage, or the frozen Godot Native Vulkan path.

## C01: missing indexed widening multiply-subtract

The old Native ANGLE engine log reports TID 1413, PC `0x6883a93c`,
SP `0x944533e0`, LR `0x68817440`, undefined instruction and SIGILL.
The recorded bytes `a6 62 50 0f 4b 30 41 a9 29 01 08 8b a5 22 61 0f`
occur uniquely at file offset `0x15cc93c` of the pinned
`stk-libmain.so` (executable ELF segment has matching file/virtual
offset). The instruction is:

```asm
15cc93c: 0f5062a6  smlsl v6.4s, v21.4h, v0.h[1]
```

It is inside `jsimd_idct_islow_neon`, not a timer instruction. PC is
four-byte aligned; the preceding indexed SMLAL instructions were supported.
The Browser old run also reported undefined instruction and SDLTimer
SIGILL at different relocated PC `0xa123993c` (matching low page offset,
not independently byte-confirmed). The task name alone is not evidence
of a timer or signal delivery problem.

The decoder accepted indexed SMULL/UMULL and signed SMLAL but omitted
indexed SMLSL/UMLSL. The shared vector executor only implemented add or
plain multiply. The fix handles the signed/unsigned indexed widening
multiply, accumulate and subtract encodings, with H/S element widths,
both Q source halves, by-element lane/register decoding and modular
arithmetic at the widened width. It does not advertise new CPU features
or remove SIGILL for reserved encodings.

Before editing the decoder, a standalone AArch64 conformance test with
legal synthetic SMLSL operands failed at the indexed vector multiply
test. Regression cases include the exact instruction word, negative
signed factors, unsigned factors, high source half, upper selected lane,
32-to-64-bit widening, modulo wrap and invalid widths. Cached and
uncached interpreter paths are covered. Additional hardware
differential cases compare the indexed variants and destination/source
alias against real AArch64 hardware through interpreter and native JIT.
The final configured Native AArch64/JIT CTest suite passed 12/12.

## C02: distinct guest events

The old Browser `AudioTrack` fatal is from PID/TID 1132, which the
ActivityManager identified as `org.podish.tests.squash.gles` when
starting the process. Tombstone: SIGSEGV/SEGV_ACCERR,
PC `0x9fa3aa74`, relative frame `0x3ae0a74` in MMAP2, fault
address `0x7f61a4a3d8`. The relative PC disassembles in the pinned
GLES APK's `libgodot_android.so` as `ldr x11, [x11, #8]` at
`0x3ae0a74` with tombstone x11 `0x7f61a4a3d0`. This is
consistent with an app-local access, not a fault in the
AudioFlinger/HAL or Pulse protocol implementation. The stripped library
and unavailable named mappings prevent stronger symbol attribution.
The process name is not proof of an audio-service fault. The old run
also repeatedly logged LMKD connection failures; this alone does not
prove the cause of the invalid application address.

The old Native ANGLE GLES3 run reports Activity relaunch, pause and stop,
then numerous duplicate Godot utility registrations and singleton
assertions, ending with `ProjectSettings` singleton instantiation error.
The guest fault is BRK at PC `0x87a9ec40` (LR equal to PC), not an
undefined instruction or a speculative thread-scheduler SIGTRAP.
The recorded 16 bytes uniquely match offset `0x3b75c40` in the
GLES library, ELF VA `0x3b76c40`, whose instruction is `brk #1`.
The guest signal mechanism correctly delivered SIGTRAP. The evidence
does not justify ignoring it, intercepting app assertions or changing
thread suspension semantics.

A new independent API 33 probe in `tests/media/android-audio` tests
normal audio service access, streaming PCM writes, playback-head
progress, pause/flush/restart/stop/release, and HOME then Activity
pause/stop/resume with another playback run. It uses a separately
generated synthetic APK, never modifies the game export. C02 game
testing is gated on this functional probe, not on the display showing
an Android boot frame.

## Stage 2 acceptance

Native and Browser were freshly published from the CPU correction.
The Native fixture is the previously verified Stage 2 stock-reference OCI
fixture, whose rootfs hash is
`359acc83e6913313e98d332c467f230c59b20a35403ce0d2c74d5cc52797d0fe`.
The Browser lifecycle fixture starts with the Stage 2 Browser rootfs
`1ffd418463afe10887b84424d8be76e6a69debd4e2978064d55d5b7844546579`.
Only disposable fixtures are used. Both game APKs are pinned:
STK `e1f2f49152abfb8f3ed0ced47981e84096758bff9758563aa3b917111a2a3cbd`,
Squash GLES `fa00fa5e04c50503ef5003c8e1cbd39ebbb50bc1416d600ffdc9bc3832fb84f8`.

### STK Native ANGLE (one trial)

Using a fresh disk-backed SilkFS upper, installation and Activity start
both returned 0. The actual STK renderer log identifies OpenGL ES 3.0
ANGLE; asset extraction, shader compilation and GUI skin loading were
observed. **The original SMLSL defect is repaired:** execution reached a
later instruction in the *same* JPEG IDCT function after multiple indexed
SMLSL instructions. The trial nevertheless failed on a **separate later
CPU gap**:

- TID 2008, PC `0x5ec919d4`, code bytes
  `a0 9e 0e 0f 01 9f 0e 0f 54 9f 0e 0f 95 9f 0e 0f`.
- Unique ELF offset/VA `0x15cc9d4` in `jsimd_idct_islow_neon`:
  `0f0e9ea0 sqrshrn v0.8b, v21.8h, #2` (signed saturating
  rounded narrowing shift). It is 0x98 bytes after the old SMLSL PC.
  This belongs to a different instruction family, not timer handling.
- Actual guest SIGILL, runner `FAIL_APP_CRASH`. The captured Native
  window was visually inspected: Android launcher, not a game frame;
  guest `admission.png` is zero bytes. No gameplay/FPS claim.

This is a newly isolated follow-up gap, not an unsuccessful SMLSL
regression. No repeated STK trial or speculative reduction of the
SIGILL checks was performed.

### AudioTrack and Activity lifecycle probe: Native ANGLE

The synthetic APK installed successfully. Actual activity log sequence
in one process: `RESUME 1`, `PASS 1`, `PAUSE 1`, `STOP 1`,
`RESUME 2`, `PASS 2`. The guest reported `AUDIO_PASS` and exit 0.
AudioFlinger reported an output mixer/HAL and recognized the app as a
notification client; no fatal from the probe or audio service. Other
unrelated guest service errors (e.g. Bluetooth) exist, so this is not
a declaration of full platform health. No acoustic-output measurement.

### AudioTrack and Activity lifecycle probe: Browser ANGLE

The same probe ran on a newly published diagnostic Browser runtime
with the Stage 2 hardware-display image. It reported `BOOT_READY`,
`PASS 1`, `PAUSE 1`, `STOP 1`, `PASS 2`, `AUDIO_PASS` and
`DONE` (exit 0). AudioFlinger reported hardware status 0, a mixer
output and nonzero HAL frame count. No AudioTrack fatal or LMKD
connection failure was recorded. Both native and Browser ordinary
playback/lifecycle paths are functional; there is no reproduced
Pulse, HAL, futex or clock failure to justify a speculative audio
production-code change.

### Godot Squash Native ANGLE: initial admission

The pinned Compatibility APK installed and started, selected
`OpenGL ES 3.0` / ANGLE and emitted `PODISH_GAME_RENDERER rd=false`
and `OnGodotMainLoopStarted`. There were no related fatal signals or
duplicate singleton error, and no LMKD connection failures. The
visible guest game scene had upright top-left Score: 0 and visible
arena pillars. However the normal Android first-fullscreen education
dialog (ImmersiveModeConfirmation) owned focus and covered the central
scene; the unmodified admission runner classified
`BLOCKED_AT_SYSTEM_DIALOG`, not a crash or pass. The screenshot was
visually inspected, and no input/gameplay/FPS claim is made from it.
A separate targeted real HOME/pause/stop/reentry test is needed to
verify the old lifecycle trigger, since this initial startup did not
relaunch the Activity.

### Godot Squash Browser ANGLE: admission

Installation/start returned 0, Activity was resumed/drawn and the
game SurfaceView/BLAST layers existed. The old AudioTrack fatal and
LMKD connection failures were not present in the captured log.
The runner attempted its ordinary immersive-confirmation UI route,
but reported `SYSTEM_MODAL_XML_UNAVAILABLE`; therefore it did not
issue an unverified click. Result: `BLOCKED_AT_SYSTEM_DIALOG`.
The actual final 540x320 Browser canvas was inspected and is black,
so neither actual scene orientation nor gameplay is established.

There is a distinct graphics-backend blocker in the Browser console:
66 WGSL parsing error records (including duplicates), including
unresolved `ANGLE_unnamed_interface_block_0` and `TODO_Operator`, plus
unavailable GLES opcodes 270/276 and invalid RenderPipeline/CommandBuffer
validation errors. The game-specific renderer line was not captured in
the guest log. These errors are not evidence of a CPU, clock or audio
fault, and were not repaired under this CPU/audio scope.

## Regression gates

| Suite | Result |
| --- | --- |
| Native AArch64 instructions, builder semantics, MMU, atomics, interpreter, exact/region/memory JIT, hardware differential, JIT pool | 12/12 pass |
| Wasm AArch64 instructions, builder semantics, MMU and Wasm JIT | 4/4 pass |
| Fiberish.Tests Core/Syscalls/Memory/Loader (including POSIX timers and thread lifecycle) | 1834/1834 pass |
| Fiberish.X86.Tests | 3277/3277 pass |
| Podish.Pulse.Tests | 53/53 pass |
| Python game runner tests | 28/28 pass |
| Python scripts tests | 61/61 pass |

The broad mixed Fiberish.Tests suite had intermittent failures in
parallel execution: the first run 2603 passed, 2 failed (VFS readiness
timeout and exec-state assertion), 1 skipped; subsequent runs 2604
passed, 1 failed (VFS readiness timeout), 1 skipped. The same readiness
timeout also occurred with a prior unmodified base-line assembly under
the broad suite; isolated HostSocketReadinessTests passed 15/15 on both
the base and corrected builds. The CPU-focused 1834 test run includes
the exec regression and passed. A serial xUnit attempt was stopped
after no completion; this is not a passing broad-suite result. No VFS
or unrelated test behavior was modified to hide the failures.

The complete unfiltered mixed suite was rerun after the game/Browser
and build jobs stopped: **2605 passed, zero failed, one pre-existing
skip** (2606 total). The earlier failed attempts remain in the evidence.
Android Python unit tests also passed 13/13.

## Targeted Native Squash HOME / reentry

A second clean **GLES-only** trial was directed at the missing lifecycle
coverage, not a repeated attempt to reproduce a frozen crash. The actual
app selected GLES 3.0 Compatibility, one process (PID 1534). A current
host-window screenshot and exact focused system confirmation were
reviewed before one normal tap; the subsequent screenshot shows the
modal gone and the game's upright arena, Score: 0 and
"Press Space or Enter to retry". No secure settings or APK changes.

HOME produced both Godot and Android pause/stop callbacks and the
background screenshot shows the Launcher. Reentry produced the
same Activity token and PID, restart/start/resume callbacks and a
top-resumed Activity. There was no guest SIGTRAP, duplicate singleton
assertion, or LMKD connection failure in this bounded trial. The
lifecycle callback/no-app-fatal gate exited 0.

**Visual recovery failed independently:** the actual reentry
`am start -W` reported `Status: timeout` (40.141 s), and both the
immediate and final screenshots (after another 20 s) show a pale
blank Activity with status bar instead of the arena. SurfaceView BLAST
transaction/jank records continued, but they are not evidence that a
valid scene was presented. This is an unresolved reentry display
failure; no evidence establishes a new CPU/JIT suspension bug, and
no speculative fix is claimed. The old auto-relaunch sequence was
not forced; the normal HOME/stop/reentry sequence was exercised.

## Disposition

- C01: the original indexed SMLSL SIGILL is fixed with independent
  conformance and hardware differential tests. The one actual Native
  STK trial advanced to a subsequent unsupported SQRSHRN instruction;
  end-to-end game admission remains failed. Browser STK was not
  repeated against that known later gap; Wasm instruction/JIT tests
  passed.
- C02: the old faults were distinct app-local events. Normal AudioTrack
  playback/lifecycle passes on Native and Browser; the old fatal
  events were not reproduced on Stage 2, including a real Native
  HOME/stop/reentry test. No Audio/CPU production change beyond the
  C01 fix is justified by current evidence. Native upright initial
  scene is visible, but resume has a blank screen; Browser has WGSL /
  GLES-command failures and a black canvas. Neither Godot backend
  has a complete game compatibility pass.
- No game FPS estimate, acoustic-output assertion, fixed-scene input,
  full exit/save/reentry or Native Vulkan result is claimed. No signed
  game APK or frozen baseline image is changed.

The external verification bundle retains original/final logs, commands,
build/runtime provenance, screenshot hashes, input SHA-256 before/after,
and a self-checked complete regular-file SHA-256 manifest. It is named
`podish-c01-c02-verify.*` outside this worktree.
