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
