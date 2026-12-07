# Android 13 C01 — saturating right-shift narrowing and STK 1.5

Base: `0e3f53bededca63268cb9deffad4c33e5f652925`.
External evidence bundle: `podish-c01-sqrshrn.X03fiT`.
This follow-up is scoped to C01 on the existing Stage 2 Round-2 fixtures. It
does not modify game admission scripts, the APK, Android images, the ANGLE
or graphics code, or the consolidated game compatibility report.

## CPU fault and correction

The prior [C01/C02 report](android13-c01-c02-cpu-audio.md) localized the
Native ANGLE SIGILL to the following instruction in the pinned STK
`libmain.so`, in `jsimd_idct_islow_neon`. The ELF file offset and VA are
both `0x15cc9d4`:

```asm
15cc9d4: a0 9e 0e 0f    sqrshrn v0.8b, v21.8h, #2   // 0x0f0e9ea0
```

The existing decoder already recognized the AdvSIMD shift-immediate
class, but `VectorShiftImmediate` only executed the non-saturating
`SHRN`/`RSHRN` narrowing opcodes (U=0, opcodes 16/17); the saturating
variants were rejected. The correction in
`libfibercpu/src/aarch64/vector.h` adds the shared saturating
shift-right-narrow executor, before the existing SIMDe dispatch:

| Source → destination | Without rounding | With rounding |
| --- | --- | --- |
| Signed → signed | SQSHRN / SQSHRN2 | SQRSHRN / SQRSHRN2 |
| Unsigned → unsigned | UQSHRN / UQSHRN2 | UQRSHRN / UQRSHRN2 |
| Signed → unsigned | SQSHRUN / SQSHRUN2 | SQRSHRUN / SQRSHRUN2 |

The [Arm Instruction Set Reference Guide](https://documentation-service.arm.com/static/6245c734b059dc5ff9a8bdab#page=1457)
describes the narrowing and upper-half writeback forms. All six base
mnemonics also support the architectural scalar forms.
The destination width is 8, 16 or 32 bits, with source elements double
that width. The immediate represents a right shift of 1–destination
width inclusive. Each lane is interpreted with the instruction's source
signedness, shifted arithmetically or logically, and saturated to the
destination's signed or unsigned range. Rounded forms are equivalent to
adding `1 << (shift - 1)` before shifting. The implementation adds the
discarded rounding bit **after** the shift (the equivalent integer
identity), avoiding even the unsigned 64-bit addition overflow case.
Saturation sets the cumulative FPSR.QC bit without clearing preceding
flags; non-saturating lanes leave it unchanged. Both operands are
snapshotted before writing the destination, including Rd=Rn.

Vector Q=0 writes the low 64 bits and clears the high half. Vector Q=1
(*2) preserves the original low 64 bits and writes the new high half. A
scalar result uses only the low source element and clears all destination
bits above its narrow element. Reserved narrow widths (immh=1000) and
reserved zero-immh encodings still stop as Undefined. The vector
immh=0000 class also contains valid AdvSIMD modified-immediate instructions;
those existing instructions are not reclassified as illegal. No
CPU-feature advertisement or native/Wasm direct-JIT builder was changed.

## CPU RED and GREEN

The tests were added and run **before** editing `libfibercpu/`. They
include the original 32-bit instruction word, all twelve vector
mnemonics, scalar forms, immediate extremes and reserved combinations.
The hardware reference explicitly loads guest v21 for the original word.

| Test | RED | GREEN |
| --- | --- | --- |
| Standalone AArch64 hardware differential | Exit 1; all 25 newly added legal encodings stopped as Undefined | Exit 0; 319 encodings × 80 states matched |
| `aarch64_instructions` | CTest exit 8; exact STK word stopped Undefined | Exit 0; passed |
| Full native AArch64/JIT CTest | — | Exit 0; 12/12 passed, 0 failed, 0 skipped |

The exact RED register mismatch was:

```text
SQRSHRN 0f0e9ea0 cached=0 stop=2
actual=fedcba9876543210:0123456789abcdef FPSR=00000002
expected=0000000000000000:7f807f007f800001 FPSR=08000002
```

The final RED artifacts are `cpu/red-hardware-differential.log`,
`cpu/red-instructions.log` and associated `.exit` files.
`cpu/red-libfibercpu.patch` is empty; the pre-implementation test patch
and hashes are in `cpu/red-tests.patch` and
`cpu/red-patch-sha256.txt`. An initial erroneous invalid-encoding test
(`0x1f0f9c20`) was removed before the final RED after disassembly
confirmed it is the legal floating-point `fmsub s0,s1,s15,s7`. The
initial logs are retained separately; the final RED has no invalid-case
mismatch.

`VectorSaturatingShiftNarrow` in `tests/native/aarch64_test.cpp`
uses an independent widened arithmetic reference (including mathematical
floor division for negatives) and 64,512 legal combinations: six
operations × 56 shift/width pairs × three scalar/vector shapes × sixteen
value patterns × two source/destination arrangements × two cache paths.
There are also two executions of the exact STK instruction and ten
reserved-encoding checks. The patterns include signed minima/maxima,
unsigned maxima, half-way ties (positive and negative), both sides of
saturation boundaries, pre-existing QC, and source lanes inactive for
scalar instructions. Tests verify destination lanes, inactive zeroing,
original low-half preservation, source immutability when Rd differs
from Rn, and preservation of FPSR except for cumulative saturation.

The real AArch64 hardware differential adds 25 legal instruction words
and five reserved words, for a total of 319 legal encodings and 16
illegal encodings. On real arm64 hardware, all legal encodings matched
over 80 states per encoding (seed 194629), including 82 baked handlers
and 22 dead-NZCV handlers. All 16 illegal encodings trapped on both
hardware and the interpreter. The JIT-enabled corpus also matched
native hardware: 143 encodings installed a direct JIT entry; 176 used
interpreter handlers. All **25 new** narrowing encodings used the
interpreter fallback, not a newly installed direct JIT entry. This was
confirmed by a diagnostic, separate copy of the test harness adding only
per-case logging of its existing `jit_installed` result
(`cpu/new25-jit-path.log`, `cpu/diag-jit-path.log`). The canonical
build artifacts were not modified by this diagnostic.

The clean native CMake build used:

```sh
cmake -S libfibercpu -B "$E/build-cpu" -G Ninja -DCMAKE_BUILD_TYPE=Release \
  -DFIBERCPU_GUEST_AARCH64=ON -DFIBERCPU_GUEST_I386=OFF \
  -DFIBERCPU_ENABLE_AARCH64_JIT=ON -DFIBERCPU_ENABLE_I386_JIT=OFF \
  -DFIBERCPU_TEST_AARCH64=ON -DFIBERCPU_BAKING_PRESET=3m
cmake --build "$E/build-cpu"
ctest --test-dir "$E/build-cpu" --output-on-failure
```

All twelve tests passed: builder semantics, instructions, MMU, host
atomics (three modes), indirect interpreter, exact JIT, region JIT,
memory JIT, hardware differential and native JIT pool. The native text
size was 2,016,052 bytes against the selected baking budget of
3,145,728 bytes.

Evidence: `cpu/CMakeCache.txt`, `cpu/cmake-key-config.txt`,
`cpu/green-build.log`, `cpu/green-ctest.log`,
`cpu/green-hardware-differential.log`,
`cpu/green-jit-hardware-differential.log` and their exit-code files.
All eight canonical test executable and dylib hashes are recorded in
`cpu/canonical-artifact-sha256.txt` and checked OK in
`cpu/canonical-artifact-check.log`. The pre-format four-file source diff
SHA-256 is
`2d34bf8cf9a38596317f4fe7e1f1a4f7d3ff995bcdc27f9e60ad1a00ccd7ed8a`;
it is byte-identical to both the E2E and regression source snapshots
(`cpu/snapshot-diff-check.log`). The changed individual source hashes
are in `cpu/final-source-sha256.txt`.
The commit hook applied clang-format only to the two C++ test files.
Replaying that exact formatter against the trial snapshot reproduced the
committed bytes; `vector.h` and the encoding corpus remained byte-identical.
The post-format incremental rebuild and 12/12 CTest rerun passed, and all
8/8 canonical executable/library hashes were unchanged. See
`cpu/postcommit-format-byte-check.log`, `cpu/postcommit-artifact-equivalence.log`
and the `cpu/postcommit-*` CTest logs. This establishes the same tested
production bytes and semantically identical test source in the commit.

## Wasm and managed regression

The same independent instruction tests were executed in the Wasm build,
with the AArch64 Wasm JIT enabled. Four of four CTest tests passed,
with zero failures or skips (builder semantics, instructions, MMU and
Wasm JIT). No separate Wasm test source was needed.

The .NET 12 preview SDK was cloned into a disposable directory; the
builds used a private `TMPDIR` without a trailing slash. All six test
projects ran unfiltered on the same source snapshot:

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| Fiberish.Tests | 2615 | 0 | 1 |
| Fiberish.X86.Tests | 3277 | 0 | 0 |
| Fiberish.SilkFS.Tests | 14 | 0 | 0 |
| Podish.PerfTools.Tests | 32 | 0 | 0 |
| Podish.Pulse.Tests | 53 | 0 | 0 |
| Podish.Wayland.Tests | 49 | 0 | 0 |
| **Total** | **6040** | **0** | **1** |

All test processes exited zero on the first run. The existing skip is
`ContainerRestartTests.NativeContainer_ImageBacked_StartStopStart_DoesNotLoseExecutable`.
The managed native build enabled both guests, AArch64 JIT on and i386
JIT off, with the 3m baking preset. Test logs, TRX, Wasm CTest XML,
source fingerprints and self-checked test binary hashes are retained
under `regression/` (`dotnet-summary.csv`, `wasm-tests.log`,
`wasm-ctest.xml`, `artifacts/`).

## Actual STK 1.5: Native ANGLE

A clean Native CLI was published with AArch64 JIT on, i386 guest off,
and 3m baking. The newly built `libfibercpu.dylib` SHA-256 is
`3f5c54434a1b1286d1ed9c33030e0d0866f745c75242a5776b40b40714483ca4`.
The trial used the unmodified `tests/android/games/run.py`, the frozen
Round-2 Native rootfs in its verified OCI fixture, a disposable
SilkFS upper and the signed, pinned APK. Independent host window
captures were targeted to the actual CLI process window.

Installation and launch both returned zero. The runner observed the
focused, resumed and drawn STK Activity, and PID 1921 was unchanged
across its 30-second observation. The application reported
`OpenGL ES 3.0 (ANGLE 2.1.1 git hash: 3a08fe158c95)`. The log progressed
through data extraction, shader compilation, and player/high-score/
Grand Prix initialization. It did **not** reproduce the old SQRSHRN
SIGILL or record a related STK fatal event. The real menu then rendered.

The actual 1080×704 Retina host-window PNGs were opened and inspected:

- `manual-loading-window.png`: STK logo and upright extraction progress.
- `manual-renderer-window.png`: upright checkerboard, Loading text,
  tips and game icons, under the standard Android full-screen tutorial.
- `manual-after-player-init.png` and final `native-window.png`:
  visible Player, Story Mode, Addons, toolbar icons, and the OK button
  of a game dialog. The Android **Viewing full screen / GOT IT** modal
  covers the central area; its appearance after the guest focus checks
  means the runner did not request a QA modal tap. No input was sent.

The final two captures are pixel-identical, SHA-256
`2309f13987022137ef1d9d499e2861314e91ac949f13bf36c763ae614a6ab093`.
The guest `admission.png` is zero bytes; the visual finding comes from
host-window captures, not the guest screencap. The unchanged runner's
automatic PNG enumeration mislabels supplementary host captures as
guest screencaps; the independent `manual-visual-qa.json` records their
correct provenance.

STK logs include `Screen size is too small!` (540×320 logical display),
missing `kartDirt` shader with a solid fallback, and texture compression
warnings. The modal-obscured dialog text is not independently readable.
Unrelated Android service errors also occurred. This is not a claim of
flawless graphics or whole-platform health.

The runner returned zero / `CAPTURES_PENDING_QA` with
`compatibility_pass=false`. The observed menu is a clear advance past
the previous JPEG IDCT fault, but the unoccluded menu, game interaction,
play, FPS, sound and save/reentry are not established. Raw runner,
engine, guest logcat, summary and images are retained under
`e2e/stk-native/`.


## Actual STK 1.5: Browser ANGLE

The Browser was freshly published from the same source patch in a
separate clean build, AArch64 only, Wasm block JIT enabled and 1.5m
baking. The new `dotnet.native.sx0al1jnbg.wasm` SHA-256 is
`40ecbc3a6d2fe27b45979d1ffb49302cb7e3adaf10e8d27fd71be83f5ade5bb4`.
The ANGLE WebGPU module and command map were copied from the verified
final Unciv WGSL module without modification. The original
`tests/android/games/run-browser-scene.py` used the verified Round-2
Browser lifecycle image and its disposable game overlay. Its documented
CTS immersive option read back `confirmed` from an initially empty
value; the trial state is discarded.

The guest booted, installed the APK, started the Activity and reported
focused/resumed/drawn Activity evidence, with `INSTALL_RC=0`,
`START_RC=0` and five `SCENE_READY` markers. The actual WebGPU adapter
was Apple metal-3; Android RenderEngine reported OpenGL ES 3.0 ANGLE.
An STK-specific renderer line was not captured before stopping, so the
RenderEngine message is not attributed to the game. There were no
related fatal events, undefined-instruction or SIGILL records. Unlike
the Native progression, there is no instruction-level evidence that
Browser execution reached the exact old IDCT PC.

A different graphics blocker was recorded beginning at T+269s:

- Two WGSL parser error records (duplicates included), at line 117,
  column 64: unresolved `ANGLE_unnamed_interface_block_0` in the
  expression referencing `_uu_screen` during `CreateShaderModule`.
- Unavailable GLES opcodes 125 (`glGetFloatv`), 270
  (`glGetUniformBlockIndex`), and 120 (`glGetAttachedShaders`), once each.
- Repeated RenderPipeline vertex buffer slot 1 (9,702) and slot 2
  (1,248) required-but-unset errors, and 10,950 Invalid CommandBuffer
  records. These are log record counts, not unique shaders or frames.

The actual 540×320 `scene-00.png` and `end-admission.png` were opened
and visually inspected. Both are near-black, with no recognizable menu
or game frame; the final maximum RGB channels are (0, 2, 4).
Their SHA-256 hashes are respectively
`07410d544790f3badae1526b4a9cd42e94771bcb6d05465ded01c9715d7a252d` and
`15dcc27cbe01c5490d4a23846ae01ce8566fedd7286d3948f101b33e023e7a83`.
No touch was sent. The original runner's documented `finish` action
was bound to the actual scene request and screenshot hash and explicitly
recorded a stop at the graphics error, not a successful scene. The
runner exited zero at T+321.154s, with `ADMISSION_ONLY`,
`operator_finished=true`, `CAPTURES_PENDING_QA`, and
`compatibility_pass=false`. Exit zero is operator-stop/cleanup, not
visual or gameplay acceptance. No subsequent trial or graphics change
was attempted.

These failures are host ANGLE/WebGPU parser and validation diagnostics,
not a guest instruction trap. There is no new guest fault PC or ELF
file offset/VA to disassemble (N/A). The previous STK CPU fault was
independently byte-matched in the pinned APK's ELF and disassembled;
`e2e/stk-previous-fault-disasm.txt` and
`e2e/previous-fault-byte-match.log` record the unique `0x15cc9d4`
offset/VA. Browser raw `console.log`, `graphics-evidence-excerpts.log`,
scene request/finish approval, runner summary, and visual QA record
are retained in `e2e/stk-browser/`.

## Frozen inputs, evidence and disposition

The original APK SHA-256 remained
`e1f2f49152abfb8f3ed0ced47981e84096758bff9758563aa3b917111a2a3cbd`;
APK signature preflight passed on both paths. Round-2 frozen inputs
were verified against their supplied manifest before and after the
trials (5/5 each), including the following rootfs hashes:

| Rootfs | SHA-256 |
| --- | --- |
| Native | `694d26a93aaccb8fa9713a92f180d9bdc5f9524797f7b18f55889106697af3be` |
| Browser | `f62004a8a702f6abc2f131be1c729ecc80c9bc335af7f6df269f1eddd039d464` |

The unchanged `verify-stage2-rootfs.py --round2-nfc` structural gate
also passed. All actual mounted Native and Browser layer hashes and
sizes were confirmed; the preserved overlays and index copies have
recorded hashes. The APK, source image/layers, and ANGLE source assets
also passed the before/after check (`e2e/input-sha256-before.txt`,
`e2e/input-sha256-after-check.log`, `e2e/actual-runtime-layer-checks.txt`).
The publish source fingerprint still matched the CPU/test source patch
after both builds. The external evidence manifest covers the raw logs,
canonical runtime and test artifacts, image indexes, checks, and
screenshots; caches, intermediate build products and duplicate frozen
image blobs are inventoried/excluded and verified separately. Guest
logs/scripts and the staged repository diff were checked for host
identity leakage (`CLEAN_NO_HOST_INFO`).

**C01 CPU gap: closed for the implemented instruction family.** All
native, Wasm and managed regressions passed, and the Native STK trial
advanced from the previous SIGILL to actual menu rendering. Native
menu UI remains obstructed by the Android modal and has game warnings;
Browser admits the Activity but remains visually blocked by a distinct
WGSL/GLES/WebGPU graphics issue. Neither backend passes full game
compatibility, gameplay/input, sound, FPS, or lifecycle/save gates.
No signed APK, frozen image, game runner, graphics code, ANGLE build,
or consolidated compatibility report was changed.
