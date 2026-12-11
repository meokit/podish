# Android 13 GLES games round 2

Baseline: `b44e29e6` (Stage 2 full source image, physically trimmed Browser
image and S03 VFS fix). This report is scoped to G13, E01, E02 and the
Shattered Pixel Dungeon (SPD) entrance interaction. It does not change the
shared compatibility ledger or the frozen Native direct Vulkan path.

The read-only pinned APKs and Stage 2 fixture were used in disposable runs;
no APK, AOSP patch, rootfs or storage policy was modified. Raw artifacts
are under `/private/tmp/podish-gles-round2.jP7605/`. Native baseline uses
the previously verified S03 CLI and Stage 2 fixture; Browser uses the
previous P03 diagnostic publish and `browser-lifecycle-image/image.json`.
These are compatibility observations, not performance measurements.

## E01 — Mindustry exact RGB888 / ES3

**Native capability boundary, not a config-selection arithmetic bug.**

The pinned APK's Arc `AndroidApplicationConfiguration` constructor
requests R/G/B = 8, A = 0, depth = 16 and stencil = 0; the AndroidLauncher
subclass enables GL30. Arc's chooser additionally compares the returned
R/G/B/A attributes for exact equality after EGL's minimum-size filter.
Consequently a returned RGBA8888 config satisfies an EGL request for
`EGL_ALPHA_SIZE=0` (minimum), but not the application's exact opaque
RGB888 requirement. The APK must not be changed to conceal this.

The native probes in this round distinguish the actual host configurations
from the single logical guest config:

| Real backend | Host EGL configs | True RGB888 A=0, D>=16, ES3 pbuffer | Guest result for R/G/B=8, A>=0, D>=16, ES3 |
| --- | ---: | --- | --- |
| ANGLE Metal | 10 | No (all enumerated color configs have A=8) | 1 config, reports A=8 |
| Zink / KosmicKrisp | 80 | No (RGB888 A=0 exists for ES2, not ES3) | 0 configs |

Evidence: `host-angle-profile-final.json`, `host-zink-profile-final.json`,
`headless-angle.log`, `headless-zink-retry.log`. The expanded
`tests/gles/host-egl-configs.py --probe-contexts` enumerates real EGL
config flags and attempts real context creation and shader compilation.
The Bionic guest smoke now explicitly tests the minimum alpha filter and
inspects the returned actual alpha attribute rather than assuming alpha
zero implies an opaque config.

`graphics/guest/egl.c` exposes a single RGBA8/D24/S8 config with minimum
size filtering. `HostGlLibrary` selects the real RGBA8/D24/S8 host
pbuffer config. Android acquired window PGR1 buffers are checked against
that selected backend format in `AngleDevice.AndroidWindow.cs`;
`LinearAndroid` is restricted to RGBA8888/BGRA8888. RGBX support in a
reader or gralloc allocation does not establish a real alpha-less default
framebuffer, opaque alpha reads or an RGBX producer copy contract. An
additional advertised config would need actual opaque render-target,
context, native visual, alpha read/write and presentation semantics rather
than reporting A=0 for this RGBA target. No false config is added.

## E02 — Native Zink ES3 profile

**Currently NOT_SUPPORTED on the selected driver; no guest-only enable.**

| Actual host probe | ANGLE Metal | Zink / KosmicKrisp |
| --- | --- | --- |
| ES3 requested context | created, current | refused, EGL 0x3005 (BAD_CONFIG) |
| GL version | ES 3.0 | ES 2.0 (Mesa 25.0.7) |
| GLSL version | ES 3.00 | ES 1.0.16 |
| Compile minimal ESSL 300 vertex shader | true | false in available ES2 context |
| Fragment texture units | 16 | 32 |
| Vertex attribute slots | 16 | 16 |
| Host EGL renderable flags | 69 (0x45) | 13 (0x0d), no 0x40 |
| Guest GLES3 gate | accepted, ES3 functional probe PASS | rejected with EGL_BAD_MATCH |

`HostGlLibrary.SupportsEs3` requires all generated GL entry points **and**
an actual ES2+ES3 RGBA8 pbuffer config, not just a proc-address stub.
`AngleDevice` advertises the negotiated mask and refuses an ES3 context
if the host cannot provide it; ES3 wire calls are also gated on context
version. The existing `es3.c` headless ANGLE probe passed actual ESSL300,
indexed/instanced rendering, 3D texture, PBO, mapping and synchronization
tests. Zink's ES2 smoke and ordinary glyph-alpha regression passed.
No ES3 context, shader or ES3-only API operation has been established on
Zink, so function addresses are not counted as capability.

A direct, read-only physical-device feature/extension enumeration of the
same KosmicKrisp ICD (`vulkan-capabilities.json`) confirmed absence of
`VK_EXT_transform_feedback`, `VK_EXT_custom_border_color` and
`VK_EXT_depth_clip_enable`, and false `fillModeNonSolid`. At minimum,
transform feedback is a definitive blocker in this Mesa build:
`zink_screen.c` sets max stream-output buffers to zero without
`VK_EXT_transform_feedback`, `st_extensions.c` derives
`EXT_transform_feedback` from that cap, and `version.c` requires
`EXT_transform_feedback` to promote the ES2 profile to ES3. The other
missing features are actual warnings/limitations, not individually proven
ES3 version gates. This is a driver-stack limit, not a claim that the Apple
GPU hardware can never implement these features. The correct future work
would require actual transform-feedback implementation and validation of
all Mesa ES3 requirements, then guest ES3 context/API/shader and PGR1
window/presentation acceptance. Neither spoofing Mesa's advertised version
nor using a software fallback is a fix.

### Native Mindustry reproducibility

Both Stage 2 native trials reached framework ready, installed the
unaltered APK and returned from `am start -W`. The real game process
then raised `IllegalArgumentException` in
`EGLImpl._eglCreateContext` / Arc `GLSurfaceView20.ContextFactory`
on GLThread, and returned to the launcher. This reproduces the original
configuration incompatibility, rather than a Stage 1 boot or install
blocker. The synthetic capability probes explain why the native guest's
enumeration cannot satisfy the exact requirement; the APK's later context
exception alone would not distinguish these failure modes.

## G13 — Unciv 5.0.5

Native baseline captures were reviewed visually, not inferred from
ActivityManager or PNG existence:

- ANGLE: upright language selector behind normal immersive education.
  The Italian label, translation note and “Pick language” are visible.
  The trial itself remains `BLOCKED_AT_SYSTEM_DIALOG`.
- Zink: same selector behind the same tutorial, with the flag and button
  geometry but no game text. A second focused trial dismissed the actual
  tutorial by reviewing its current screenshot and tapping its ordinary
  confirmation button. The full unobstructed selector still has no
  language labels or bottom button text. This is **G13 reproduced on
  healthy Stage 2**, not a SystemUI or keychain obstruction.

Actual captures: `unciv-native-angle/native-window.png`,
`unciv-native-zink/native-window.png`,
`unciv-zink-trace/native-modal-after.png` and
`unciv-zink-trace/unciv-language-before.png`. The latter two establish
the unoccluded visual failure. No unlabeled control was pressed.

Direct application-scoped tracing (temporary separately compiled
diagnostic assembly; no APK or product instrumentation change) correlated
PID 1785 with `com.unciv.app` in ActivityManager. The real calls in
`unciv-zink-trace2/boot.log` show:

- 32-entry sampler and LOD-bias arrays in the same program.
- Actual 1024x1024 RGBA/UNSIGNED_BYTE initial font texture 16; a series
  of incremental glyph uploads, e.g. 65x133 with 1,537 nonzero alpha
  bytes and maximum alpha 255. This rules out empty CPU-side glyph data
  for those actual updates.
- Actual `GL_LINEAR_MIPMAP_LINEAR` minification / `GL_LINEAR`
  magnification, regeneration on texture unit 1, and bias -0.5 on
  slots 1 and 3 followed by indexed game draws.
- A targeted synthetic 1024x1024 blank RGBA atlas / incremental upload /
  regeneration / minification / full sampler-array shader probe at the
  real reported unit count (16 ANGLE, 32 Zink) passed the blue sprite,
  white minified glyph and transparent edge pixel assertions on both
  backends (`atlas-angle.log`, `atlas-zink.log`). This is a negative
  root-cause control: it does not reproduce G13 or justify rewriting
  texture upload or claiming a fix.

A further diagnostic read back the actual generated font textures via a
temporary host FBO (restored prior binding; no product readback path).
In `unciv-zink-gpu-trace/boot.log`, game PID 1866's first populated page
(texture 16) received 78 valid-sized, nonoverlapping incremental glyph
uploads. Its first 65x133 glyph had 1,537 nonzero alpha bytes at the
guest upload boundary, yet the same subrectangle read from actual GPU
level 0 after generation contained **zero** alpha; levels 1–4 also
contained zero alpha, all successful FBO readbacks. The second page
(texture 17, 44 incremental updates) had 2,737 nonzero alpha values at
the first sampled subimage and exactly 2,737 at GPU level 0; its
lower mip levels contained 759, 226, 78 and 21 nonzero alpha values.
The diagnostic GPU readback itself changes the rendering workload and
showed a few partial glyphs (e.g. the percentage next to the Italian
language); this still fails visual acceptance.

This localizes G13 beyond CPU font generation to loss of valid atlas
subimage content on the actual native Zink GL resource path, before
sampling. It is not proof of a general alpha, shader, swizzle or
presentation defect. Targeted synthetic variations with two atlas pages
and the traced upload geometry interleaved with separate EGL context
submission also passed; a deterministic standalone reproduction has not
yet been established. These passing controls alone did not justify a change.


### Deterministic reproduction and narrowly scoped fix

A subsequent real-upload diagnostic additionally isolated per-call GL
errors and checked the region immediately after the first subimage,
before the final mip generation. Both the bridge and native GL reported
zero error for the first atlas updates, and the ordinary texture was
not a writable EGLImage. The previous (unrelated) GL error 0x500 was
preserved. Texture 16 still returned zero alpha immediately after its
first valid 65x133 upload; texture 17 returned the expected alpha. See
`unciv-zink-upload-errors/boot.log` and
`unciv-zink-upload-readback/boot.log`. Introducing the diagnostic
readback immediately after an upload changed the actual language
selector's rendering (visible text for later glyphs); that was a
diagnostic, not an acceptable product readback solution.

The actual call sequence includes initial sprite texture and mip
generation, an earlier draw, then the blank mipmapped font page followed
by partial level-0 writes. Reducing that ordering reproduced the bug
in a normal Bionic GLES2 pbuffer using only an earlier ordinary texture
draw and one synthetic 1024x1024 atlas, followed by one subimage and
regeneration. The checked-in `tests/gles/glyph-mipmap-update.c` failed
on the unmodified Zink CLI (`glyph-mipmap-baseline-zink.log`):
sprite blue 255, glyph RGB 0,0,0, transparent edge 0, GL error 0. ANGLE
rendered the corresponding white glyph. Completing GPU work before
the update produced white on Zink. Merely flushing before or after
initial generation, finishing before that generation, or finishing
after all subimages did not fix the reproduced failure.

The fix in `AngleDevice.DispatchOrdinaryGl` is limited to the native
Zink ordinary 2D texture path. Remember outstanding mipmap generation
per native GL context, and complete that work **once before the next
ordinary 2D subimage update**. Do not wait on every glyph, draw, upload,
or swap; there is no CPU readback, shader/format override, false
capability, or change to the separate writable EGLImage/PGR1 path.
This is an observed ordering workaround for the selected Zink driver,
not an assertion that all underlying Mesa or Vulkan implementation
defects have been corrected.

The final Bionic headless runner includes the new regression for both
backends. Both now produce a white minified synthetic glyph and correct
blue sprite/transparent edge, GL error 0. The actual native game was then retested using the production fix
(no diagnostic tracing/readback enabled). Both ANGLE and Zink booted,
installed the pinned APK and reached the focused resumed/drawn game
after review and dismissal of the ordinary immersive tutorial.
The actual unoccluded final Native Zink window PNG visibly contains
English (100%), Français / French, Bahasa Indonesia / Indonesian,
Italiano / Italian, the translation note and the Pick language button.
The equivalent Native ANGLE PNG shows the same labels. Both exact
saved PNGs were directly viewed.

**G13 Native Zink missing-text visual acceptance: PASS at the language
selector.** This closes the reported rendering defect for this scene,
not full gameplay. Evidence:
`unciv-zink-fixed/native-window.png`,
`unciv-zink-fixed/native-modal-after.png`,
`unciv-angle-fixed/native-window.png`, and
`manual-visual-qa.json`.

### Browser ANGLE Unciv result

The initial Stage 2 Browser trial booted, installed and launched
Unciv, but the immersive tutorial held focus; the actual end capture
was black. A second diagnostic trial used the existing disposable
CTS immersive-confirmation option (only the one-time tutorial, no
credentials or permissions). The game held focus through 53 consecutive
scene observations, but both `unciv-browser-scene/scene-00.png` and
`end-admission.png` were visually black. Thus P01 is not the explanation
for the remaining Browser visual failure; **Browser Unciv visual
compatibility remains not established**. No guess-coordinate input was
sent. The native-Zink fix is not claimed to repair Browser ANGLE.

## SPD 3.3.8 — entrance interaction

Native ANGLE on the full Stage 2 fixture rendered the actual upright
entry, including all text, after a reviewed normal system modal tap.
A separate focused native diagnostic used the same 540x320 target
(194,279) selected from the *current* window capture and issued exactly
one normal Android `input tap`. The guest rechecked the focused window
and screen geometry. The input returned 0, and the actual final window
visibly advanced to **Choose Your Hero** (six hero tiles). This is an
entry-to-selection result, not a full stable gameplay or frame-rate
gate. It establishes that the button, game route, and target coordinate
can work on the healthy Stage 2 platform.

Browser reproduced the original unchanged entrance after real canvas
pointer down/up. Both a normal short click (about 2 ms between DOM
events) and a 150 ms held click (observed 152 ms) left the same entrance.
The guest recognized a direct touchscreen, raw ABS_X/Y 0..32767,
logical X 0..539/Y 0..319, orientation 0 and a 540x320 logical/physical
display viewport. The CSS canvas also measured exactly 540x320;
the target was not mis-scaled or rotated.

The final temporary Browser wire instrumentation logged the actual
frontend call with coordinates (194,279) for both pressed states.
Both 13-byte packets were successfully written; aligned queue readable
bytes rose 16 then 32. No corresponding worker `pollInputPacketInto`
read or complete guest evdev sequence was recorded through repeated
focused scene observations. The entrance remained visibly unchanged.
This pinpoints the observed blocker **after successful canvas/SAB
enqueue and before worker input dispatch**, not a missing DOM pointer,
game hit area, or slow press/release. Source review finds that
`BrowserSchedulerHostBridge.WaitForEvent` polls/dispatches the input IRQ
while the scheduler's normal runnable loop separately polls HTTP RPC.
A continuously rendering game can remain runnable, unlike the
sleeping lifecycle control. This is the precise next scheduler
investigation; a separate scheduler change and busy-loop input regression
are needed to prove causality and repair it. Do not mask it with fake
game touches, arbitrary retry taps, synthetic gameplay claims or
frontend coordinate changes. Scheduler/VFS changes are outside this
GLES/canvas worktree's authorization.

Visual evidence:

- Native: `shattered-native-input-final/spd-before-touch.png`,
  `shattered-native-input-final/native-window.png`, reviewed actual
  window captures with normal input and guest focus markers.
- Browser: `shattered-browser-input/scene-00.png` / `scene-01.png`,
  `shattered-browser-hold/scene-00.png` / `scene-01.png`,
  `shattered-browser-wire/scene-00.png` / `scene-01.png`, plus
  `console.log`, `guest-markers.log` and exact approval JSONs.
- No change to either game APK or shipped Browser frontend was made.
  Wire logging was applied to an isolated copy of the prior publish.

## Browser Mindustry result

Stage 2 Browser framework ready, pinned APK install and am-start all
succeeded. PID 1235 was started for the game then ActivityManager reported
that it died; subsequent snapshots have `mCurrentFocus=null` and the
actual end PNG is Android wallpaper, not the game. The runner reports
`BLOCKED_AT_LAUNCH` without a causally attributed app fatal event; do
not infer this is the exact native EGL config failure. No working game
menu was established. See `mindustry-browser/console.log`,
`guest-markers.log`, `summary.json` and `end-admission.png`.

## Post-fix native regression gates

All run from the fixed production `Podish.Core.dll` (built from the
current worktree, diagnostic tracing absent) on the verified Stage 2
fixture and previously validated native runtime dependencies:

| Gate | ANGLE | Zink |
| --- | --- | --- |
| AArch64 Bionic direct-host, glyph and new mip/update probe | PASS | PASS |
| Real ES3 Bionic functional rendering probe | PASS | correctly not advertised |
| PGR1 native window reader | PASS | PASS |
| PGR1 native window writer | PASS | PASS |
| Stage 2 frame lifecycle / HOME / touch / reentry / exit | PASS | PASS |
| Producer GL readback counts | 60 + 1 + 60 | 60 + 1 + 60 |
| Native lifecycle pixel/stripe checkpoints | 3/3 PASS | 3/3 PASS |
| Continuous SystemUI PID | 369 | 366 |

The lifecycle runs both returned
`PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`; the raw
`fixed-lifecycle-angle/summary.json` and
`fixed-lifecycle-zink/summary.json` retain the actual producer,
visual and SystemUI evidence. This is not continuous presented-frame
or game FPS evidence.

Other final tests:

- `python3 -m unittest discover -s tests/gles -v`: 17 passed.
- `python3 -m unittest discover -s tests/android -v`: 13 passed.
- `python3 -m unittest discover -s tests/android/games -v`: 28 passed.
- `node tests/android/browser-touch-queue.mjs`: PASS.
- Full mixed AArch64/i386 `Fiberish.Tests`: 2,605 passed, one
  preexisting skip, zero failed. The first AArch64-only invocation
  was not a valid mixed suite, and the first mixed external build
  lacked its relative Linux guest fixture; these failed attempts are
  retained. Copying the fixture into the external artifact root and
  executing the complete mixed suite on the fixed source passed.
- Pinned APK SHA-256 verification and Stage 2 native/browser rootfs
  manifest verification passed. No frozen path was modified.

## Current S03-baseline Browser publish and re-verification

The first Browser observations above used the read-only, known-good P03
publish from `4daaf69d`, which predates the S03 mount-identity commit.
To avoid attributing anything to an older runtime, a fresh publish was
built from an external source snapshot of `b44e29e6` plus the production
G13 change, with the same Release/AArch64, 1.5m baking, WASM block JIT
and boot-profile options. The matching ANGLE WebGPU assets were copied
unchanged. Build exit 0 is retained in `browser-publish.exit` and the
fresh runtime is `browser-publish/wwwroot`. All four current trials used
the same verified Stage 2 `browser-lifecycle-image`; the SPD wire
logging was confined to a private clone.

| Current source Browser trial | Result |
| --- | --- |
| Original P03 frame lifecycle runner | PASS, producer 60 + 1 + 60, 3/3 pixel/barcode QA, real canvas touch and lifecycle |
| Unciv 5.0.5 | `ADMISSION_ONLY`; current focused game and black scene/end PNG, no touch |
| Mindustry 160.8 | `FAIL_APP_CRASH`; observed real GLThread fatal, no menu |
| SPD 3.3.8 | Entry render visual PASS; same input stall after correct SAB enqueue |

The current Mindustry trial additionally established the actual app
GLThread 30 fatal for PID 1371: `IllegalArgumentException` in
`EGLImpl._eglCreateContext`, `GLSurfaceView20.ContextFactory.createContext`.
That is the same exception path observed on both native backends.
The shared guest EGL shim still exposes only the RGBA8 config; there is
no evidence of a legitimate opaque RGB888 ES3 configuration. The
end PNG is the launcher. This strengthens E01 beyond the older
process-death-only Browser observation, without inventing a false config.

The current SPD wire trial reproduced both actual frontend payloads and
successful SAB writes (13 bytes each, readable 16 then 32), no worker
read or counted evdev sequence, and an unchanged entrance PNG. The
original P03 runner passed its real canvas touch on the same current
runtime. This differentiates the input stall from a broken generic
canvas coordinate transform, and localizes follow-up to non-idle
scheduler IRQ/input dispatch. No scheduler change is in this commit.

Current artifacts: `current-browser-lifecycle/`,
`current-unciv-browser/`, `current-mindustry-browser/`,
`current-shattered-browser-wire/`. Their captures were directly
reviewed for game visibility and interaction state. All Native
and both Browser rounds' relevant logs had zero occurrences of
`Failed to connect to lmkd`, `SLOW OOM ADJ`,
`ClassLoaderContext checksum mismatch`, `traced_probes`, `rild`, and
`Application Error: com.android.keychain` in the audited files
(`platform-health-native-and-reference-browser.json` and
`platform-health-current-browser.json`).

## Disposition

- **G13 Native Zink**: fixed and real-language-selector visual PASS.
  Native ANGLE control PASS. Browser Unciv remains black despite
  framework/Activity admission and the current runtime's P03 PASS.
- **E01**: exact opaque RGB888/ES3 requirement is unsupported by the
  current native real host/guest profiles. Browser now also reproduces
  the actual context failure. No fake alpha-zero config or APK change.
- **E02**: real Zink host ES3 context/GLSL unavailable, at least
  transform feedback capability definitively absent. Retain the truthful
  ES2 gate rather than claiming GLES3.
- **SPD Browser**: entry rendered, Native ordinary Android tap reaches
  hero selection; Browser stall is localized between successful SAB
  write and worker dispatch during the running game. Stable Browser
  menu remains NOT_ESTABLISHED. Scheduler changes remain separately
  scoped.

No gameplay FPS, complete game route, continuous presented frames,
or sound compatibility is claimed. The actual raw captures and audit
scripts remain external; `sha256.txt` inventories the canonical
evidence and tested native/Browser runtime artifacts. The APKs and
Stage 2 rootfs manifests were verified again after testing.
