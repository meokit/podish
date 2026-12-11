# G11 / P1 — Direct Vulkan row orientation

Base: `b44e29e6`. Scope: ordinary Vulkan rendering/presentation only.
**Status: normal row-order contracts verified; Godot-specific G11 remains
open. No production flip or other renderer change is justified by these
results.**

## Safety and historical evidence

The Godot Mobile Vulkan host SIGSEGV path is frozen. No Godot APK was
installed or launched in this investigation, no game replay or fault
injection was performed, and no crash-path experiment was added.
The supplied read-only `godot-vulkan-admission/summary.json` reports
`BLOCKED_AT_LAUNCH`; its QA record has no captures and no valid game
frame. The earlier inverted game observation is a separate historical
failure, not a current screenshot oracle. This report does not claim
that Godot gameplay, renderer correctness, or the frozen crash is fixed.

## Contract and diagnosis

- Vulkan positive-height viewport maps NDC y=-1 to image row zero.
  Negative static/dynamic viewport intentionally reverses the triangle;
  it must not reverse framebuffer clear rectangles or transport rows.
- `DirectVulkanNativeBuffers.RecordCopies` copies the private optimal
  image to the imported PGR1 VkBuffer with bufferRowLength=pixel stride,
  zero image offset, and the exact extent. Reimport copies in the reverse
  direction using the same coordinates. There is no native WSI or
  intermediate GL window flip at this boundary.
- Gralloc is backend-neutral; HWC passes dmabuf flags zero, not
  `Y_INVERT`. Wayland's `WaylandLinuxDmabuf` retains explicit protocol
  inversion metadata; `DesktopVulkanRenderer` imports non-inverted
  linear PRIME and uses the ordinary surface mapping. The compositor
  samples shared storage by row pitch. No change to these paths.
- Distinguish the old standalone guest ANGLE diagnostic profile from
  the actual Native Vulkan product combination: Vulkan app producer +
  Host GL RenderEngine + PGR1 + independent Vulkan compositor. An
  initial diagnostic using guest ANGLE presented no Android layer:
  RenderEngine EGLImage import failed (0x300c), then Wayland rejected
  an unpublished PRIME buffer. A real stock surface could still return
  successful vkQueuePresentKHR; the wallpaper screenshot is **not** a
  direction pass. The combined product profile draws the asymmetric
  layer correctly without a production change.

Changing the common PGR1 consumer or flipping every Vulkan release
would incorrectly invert the already-correct output. The evidence
localizes no reproducible row-order defect in the normal paths tested.
Do not infer a Godot-specific cause from the absence of a generic
failure, or from the failed guest ANGLE diagnostic alone.

## Regression gate

`android-stock-native-color-draw.h` now renders four different GPU
clear rectangles and an asymmetric red SPIR-V triangle. For the positive
viewport, its vertices are (4,4), (28,4), (16,28) on a 32×32 image.
The exact pixel-center oracle validates **every** pixel, using
the actual byte pitch between rows, with no CPU presentation relay.
Counts (288 red pixels and 736 non-red pixels) alone would accept a
vertical flip. The upper corner colors alternate on a second
publication; the third native-buffer frame verifies LOAD retention.
For the real swapchain test, the sequence is positive, negative static,
negative dynamic, positive. The app requests maintenance1 through the
stock extension interface and requires identity surface transform.
All operations are small, ordinary Vulkan 1.0 + maintenance1 work.

- Stock loader + PGR1: private optimal render, release-copy to real
  exported fd, exact per-pixel readback after GPU completion; optionally
  present through the actual HWC Wayland helper (three GPU frames).
- `allocator-orientation`: actual HIDL allocator, AHardwareBuffer and
  mapper readback. Positive-only orientation mode separate from the
  older usage-validation test; no new invalid-use cases.
- `swapchain`: actual stock libvulkan AImageReader ANativeWindow and
  BufferQueue, acquire/draw/present, exact AImage plane row stride and
  pixel values. No fabricated window, advertised format or service.
- `surfacecontrol`: a normal, privileged SurfaceControl test layer,
  native ANativeWindow via JNI, public Vulkan WSI, real SurfaceFlinger,
  Host GL consumer and HWC. The final positive frame is scaled to the
  540×320 Android display and held briefly for a real macOS host-window
  screenshot. The script checks both probe exit and screenshot pixels.
  A wallpaper-only capture fails the oracle. No APK or game is used.

Reproduction uses the existing prepared Android boot fixture; it is
copied into a new scratch directory by the runner. See
`run-android-direct-boot.sh` for its nine positional arguments.
For the standalone stock loader:

```sh
PODISH_VK_STOCK_NATIVE_BUFFER=1 PODISH_VK_STOCK_COLOR_BUFFER=1 \
  tests/vulkan/run-android-vulkan-loader.sh "$cli" "$android" "$driver" "$headers"
# Add these for actual Wayland presentation:
# PODISH_VK_STOCK_PRESENT=1 PODISH_VK_COMPOSITOR="$compositor"
# PODISH_VK_STOCK_ORIENTATION_CAPTURE=1 keeps the final real frame visible
# for five seconds. Capture the CLI window and check it with:
python3 tests/vulkan/check-native-orientation-screen.py "$capture"
```

For the Android service tests, select `PODISH_ANDROID_BOOT_PROBE` as
`allocator-orientation`, `swapchain`, or `surfacecontrol`.
The last requires `PODISH_ANDROID_SDK`, `PODISH_ANDROID_D8`,
`PODISH_ANDROID_HOST_GL_GLUE` (directory containing the actual guest
EGL adapter), and the usual explicit Host GL ANGLE configuration.
It automatically captures the CLI window and calls
`check-native-orientation-screen.py --surfacecontrol`.
A real display session, Swift, screencapture and Python Pillow are
required for the screenshot gate.

## Verification record

All new run artifacts are isolated in a fresh
`/private/tmp/podish-g11-verify.HxFaXO/`. Existing boot/driver inputs
were read-only; output logs, CLI copies and captures stay outside the
repository. Paths below are relative to that directory.

| Gate | Result | Evidence |
| --- | --- | --- |
| CLI managed publish from this worktree | PASS | `build-retry.log`, `cli/` |
| Stock public Vulkan render, exported PGR1, same-import LOAD and reimport round-trip | PASS | `stock-reimport.log`, exact per-pixel oracle |
| Stock Wayland GPU presentation (three frames and retirement) | PASS | `present-quadrants.log`, `present-quadrants-engine.log`, `wayland-quadrants.png`, `wayland-screen-check.log` |
| Actual HIDL/AHardwareBuffer mapper | PASS | `allocator-orientation/android-trial/output/runner.log`, probe exit 0 |
| Real AImageReader swapchain, positive/static-negative/dynamic-negative/positive | PASS | `swapchain-viewports/android-trial/output/runner.log`, four exact readbacks, identity transform, exit 0 |
| Real Vulkan SurfaceControl swapchain, combined product profile | PASS | `surfacecontrol-viewports.log`, `surfacecontrol-viewports/android-trial/output/runner.log` and `surfacecontrol.png` in the same output directory |
| No-Vulkan Bionic gralloc neutral ABI | PASS | `neutral.log`, canonical odd dimensions/formats/pitch |
| Host ANGLE/Zink reader/writer | PASS | `gles-{angle,zink}-{reader,writer}.log` |
| Ordinary Bionic GLES regressions, unchanged scripts | PASS | `gles-{angle,zink}-headless.log` |
| Actual GLES SurfaceFlinger/HWC composition, both host backends | PASS | `gles-{angle,zink}-sf.log`, both `android-trial/output/surfaceflinger.png` |
| Wayland managed suite (initial managed build) | PASS | 49/49, `wayland-tests.log` |
| Vulkan/PGR1/SharedGpu managed tests (initial managed build) | PASS | 48/48, `fiberish-vulkan-pgr1.log` |

All captured Vulkan and GLES acceptance images were visually reviewed.
Vulkan shows blue/green above yellow/cyan and the red base at the top.
GLES shows blue in the lower-left and green elsewhere, preserving G04.
The guest-ANGLE-only diagnostic wallpaper (`surfacecontrol.png` at
the evidence root) was also reviewed and correctly rejected by the
screenshot oracle. It does not count as acceptance.

Residual failures outside the new normal gates: the historical
`run-native-buffer-present.sh` / `run-direct-bridge.sh` tests stop at
their 16-extension ceiling on the current Vulkan profile; a temporary
test-only capacity increase reached the next obsolete result-code
expectation. The legacy allocator test stops at its prior usage
validation assertion before drawing. Neither expectation was relaxed
for its old test; the positive-only allocator orientation gate and
stock-loader/reimport gate independently exercised the valid path.
No production policy/validation or shared GPU epoch was changed.
The historical probes are not reported as passed.

The initial full Fiberish suite using the prebuilt native CPU library
had 2604 pass, 1 skipped, 1 failure in
`Elf64LoaderTests.ProcessEntry_Uses64BitVectorsAndRunsTheInterpreter`.
A retry with the older boot-specific JIT library is not a valid full
unit-test configuration (79 failures); that temporary binary swap
was restored. A source build and final unit regression are recorded
separately below.

Final source rebuild (managed CLI and libfibercpu from this worktree,
Clang 21, 1.5m preset) succeeded in `cli-fresh-native/`; see
`build-fresh-native-parallel.log`. On that CLI the exact stock renderer
and reverse import passed again (`stock-fresh-native.log`), neutral
gralloc passed (`neutral-fresh-native.log`), and three actual GPU
compositions plus a correct host screenshot passed
(`present-fresh-native.log`, `present-fresh-native-engine.log`,
`wayland-fresh-native.png`, `wayland-fresh-native-check.log`).
The Android boot tests used the fresh managed build and the existing
boot-compatible JIT library, as allowed by the boot runner.

Final unit suites from the source build: Wayland **49 passed**;
Fiberish **2605 passed, 1 skipped, 0 failed** on retry
(`wayland-fresh-native.log`, `fiberish-fresh-native-retry.log`).
The first full source-build run timed out in two unrelated 1-second
VFS/pipe readiness tests; an unchanged retry passed.

The verification directory contains `sha256.txt` for the principal
logs, binaries, captures and committed source diff, and the hash
verification result. G11 game closure remains explicitly pending a
separately authorized, safe Godot scenario after the freeze is lifted.

## G11 actual Godot scene closure — 2026-12-07

**Case A: upright on `e641ee96` with the complete Stage 2 Native image.**
The preceding pending/frozen-game section describes the earlier synthetic-only
investigation. This subsequent, explicitly authorized run installs and launches
only the fixed local Squash Mobile export in a fresh disposable Native guest.
It does not reproduce or investigate the historical host crash.

The original host-window screenshot shows vertically inverted lettering, with
the score at bottom left. In the new, untransformed host-window capture
(`game/native-window.png`, 1080×704 including window chrome), the score
**Score: 0** is at top left, **Press Space or Enter to retry** is upright at
center, and the arena, blue creeps, columns and shadows are visibly rendered.
Both images were visually inspected. The game was not restarted or given any
gameplay input. The actual game log declares Vulkan 1.4.354, Forward Mobile,
and `PODISH_GAME_RENDERER rd=true api=1.4.354`; this is not a GLES
fallback or an inference from SurfaceFlinger alone.

The combined product configuration is Direct Vulkan native-buffer producer +
Host GL ANGLE RenderEngine + PGR1 + Vulkan Wayland compositor. The source
Stage 2 GPU configuration and gralloc are retained. Only the independently
built HWC/Host GL adapters and generated Direct Vulkan HAL are mounted in the
disposable fixture. No framework/preopt overlay, stock init replacement,
guest ANGLE substitution or production renderer flip is used.

The evidence supports closure of the observed vertical-inversion symptom for
this exact game and configuration, after the preceding G04/platform work.
It does not isolate which preceding change fixed it, establish a general
Godot correctness or performance guarantee, or justify a new row flip.

### Reproduce

Use a new external scratch root as `OUT` and the pinned source at
`e641ee96`. All paths below are explicit inputs; do not modify those inputs.
Archive the source into the scratch root to keep build/intermediate output
outside the checkout. Set `DOTNET` to the SDK executable matching
`global.json`, and `LLVM` to the Clang 21 bin directory. Set
`GRAPHICS_SERVICES` to the verified Stage 2 HWC/EGL adapter fixture,
`ROOTFS` to the full Native tar, `APK` and `EXPORT_MANIFEST` to
the matching local Mobile export and its manifest, and the remaining
graphics paths to the trusted host libraries.

```sh
OUT=$(mktemp -d "${TMPDIR:-/tmp}/podish-g11-godot.XXXXXX")
mkdir "$OUT/source" "$OUT/tmp" "$OUT/dotnet-home"
git archive e641ee96 | tar -xf - -C "$OUT/source"
# From the checkout containing this report, copy the new test harness.
cp tests/vulkan/run-godot-orientation.py "$OUT/source/tests/vulkan/"
cd "$OUT/source"
export TMPDIR="$OUT/tmp" DOTNET_CLI_HOME="$OUT/dotnet-home"
export CC="$LLVM/clang" CXX="$LLVM/clang++" CMAKE_BUILD_PARALLEL_LEVEL=12
"$DOTNET" publish Podish.Cli/Podish.Cli.csproj -c Release \
    -p:AArch64Jit=ON -p:FiberGuestI386=false -p:NativeClangDir="$LLVM" \
    -p:FibercpuBakingPreset=3m -o "$OUT/cli"
swiftc tests/gles/surfaceflinger-window.swift -o "$OUT/window-finder"
python3 android/prepare-stage2-native-fixture.py "$ROOTFS" "$OUT/fixture" \
    "$GRAPHICS_SERVICES" "$DOTNET" "$OUT/cli/Podish.Cli.dll"
python3 graphics/bridge/generate.py "$OUT/vulkan.podish-direct.so" --hal
python3 tests/vulkan/run-godot-orientation.py --cts-immersive-confirmed \
    --out "$OUT/game" --fixture "$OUT/fixture" --apk "$APK" \
    --local-export-manifest "$EXPORT_MANIFEST" --build-tools "$BUILD_TOOLS" \
    --cli "$OUT/cli/Podish.Cli.dll" --dotnet "$DOTNET" \
    --angle-dir "$ANGLE_DIR" --compositor "$COMPOSITOR" \
    --vulkan-driver "$DRIVER" --vulkan-hal "$OUT/vulkan.podish-direct.so" \
    --validator "$VALIDATOR" --window-finder "$OUT/window-finder"
```

The separate test runner reuses the actual Native admission workflow and
local-export/APK signature checks. `--cts-immersive-confirmed` initializes
only the one-time fullscreen tutorial in disposable user 0, with an explicit
readback; it does not change permissions or credentials. `/data` is
discarded after the run. The runner requires ordered admission, correct
graphics profile, Godot's Mobile Vulkan evidence, a valid host-window PNG
and a still-live CLI before cleanup. Its exit status is a capture/admission
gate, **not** an automatic orientation verdict: inspect the game text in
`native-window.png` rather than asserting that any valid PNG is a pass.

### Evidence and regressions

| Artifact / input | SHA-256 |
| --- | --- |
| Full Stage 2 Native rootfs | `359acc83e6913313e98d332c467f230c59b20a35403ce0d2c74d5cc52797d0fe` |
| Fixed `squash-vulkan.apk` | `80a2dbdd4481f2244e24a9341a81c76f51d42ae70d866e866683d0bba9e9dfac` |
| Local export manifest | `931499debef42f130845cf0f1119c7c7737cd939ef7274f5b836f9222e653de7` |
| Fresh CLI DLL | `3e84cafa7128d02d18514d524d0a4f5affe1a0aa6f9c7ab3a7eee0e5c90188d8` |
| Fresh native CPU library | `37370020fd963040c9862e471fb7ef16d242d99f2270272b243d0ad51306bc60` |
| Generated Direct Vulkan HAL | `afded6d491a7e9bd8d796f53183f26f795429d3a626b0faca6f8337e5e906888` |
| KosmicKrisp host driver | `519503231ebd3690995742631306d919e6784a6dad37337834ccb7cc898442ed` |
| Host compositor | `9ba43bbc0ccee0ec68f8ea9fb934a352ae4f8af2aa7c46d5554c8b75d82e3cf4` |
| SPIRV-Tools validator | `6b9e9f9b1ffe6e9d264c547dd53e997dedc46a6800528b1c0d38eee143e2c907` |
| Historical inverted frame (read-only reference) | `c22b2a5746e11d0f8a40d315c97bd1b68f1b4906e3152e3ffba37930d9701e94` |
| Actual upright `game/native-window.png` | `f6819cf4fb2f45292b08d585fc3feb2192685116a6d888f6d8235cdc839fa2b2` |
| `game/android-trial/output/runner.log` | `7fe9f90c36469d565bc718ecb5c82d25f0107cb667d697e468a3266b05930f0a` |

The scratch root contains the exact build and launch scripts, fixture
provenance, guest logs, original captures, visual review record and
self-checked `sha256.txt`. The first trial's early captures were black,
before Godot's main loop completed initialization; they are excluded from
orientation acceptance. Its guest `admission.png` is zero bytes and the
SurfaceFlinger latency snapshots contain no useful timestamps. The actual
host window was captured after `DONE` while its exact launched process was
still live, and is the orientation evidence. No FPS or gameplay-input
success is claimed.

| New gate (same source CLI) | Result |
| --- | --- |
| Fixed APK signature and local export preflight | PASS |
| Boot, CTS readback, actual `podish_host` / `podish-direct`, install and launch | PASS |
| Resumed/focused/reportedDrawn Activity and Forward Mobile Vulkan | PASS |
| Actual unmodified host-window screenshot review | **PASS — upright** |
| Stock public Vulkan/PGR1 asymmetric native-buffer render, 3 frames, reimport | PASS (`stock-reimport.log`) |
| `Podish.Wayland.Tests` | 49 passed, 0 failed |
| `Fiberish.Tests` DirectVulkan/Pgr1/SharedGpu filter | 48 passed, 0 failed |
| `test_godot_orientation.py` (CTS initialization and actual renderer gate) | 2 passed |

No production Direct Vulkan, GLES, PGR1 or other runtime source was changed.
The previous comprehensive direction regressions on this same source remain
applicable; this follow-up reran the relevant stock oracle and managed
regressions without relaxing any existing gate. No case-B workaround was
necessary.

A second independent disposable clone (`game-repeat/`), using the
final committed capture runner, also completed admission and explicit
Forward Mobile Vulkan verification. The original macOS host-window PNG
was inspected separately: the score is again at top left and the retry
prompt is upright at center. This time the arena is empty of visible
creeps; both trial screenshots represent real game UI, not identical
frame content. The repeat's guest screencap is again empty and excluded.

- `game-repeat/native-window.png`: SHA-256
  `00c4ade934cb370daf56f59724d9de925e3f85ed1d3430a41afb25837762ca9d`.
- `game-repeat/android-trial/output/runner.log`: SHA-256
  `8c9100ee50f835c34c9e29b96d44e9980f6f63ddbf9c1af1f6d0aa374eae304d`.
- `game-repeat/orientation-result.json`: admission-only, CTS readback
  ready, Forward Mobile Vulkan true, done, CLI still live before voluntary
  cleanup. Independent visual review: **PASS — upright**.
