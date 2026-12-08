# Android 13 Round 6 / Browser Track 4

## Fixed inputs and scope

Source baseline: `97de645e`, branch `feat/browser-luanti-godot-stk-q03`.
All new build and raw trial evidence is under
`/private/tmp/podish-browser-round6.jgQbwy/` (paths below are relative).
The NFC Browser lifecycle image has SHA-256
`c50eafcdb276bde91d7f933a9757f7a0638514cb95ed95845298aa0c98591d36`.
The original image, APKs, ANGLE module, Native reference and SDK were not
modified. The Browser diagnostic publication was rebuilt from HEAD with
`WasmBlockJit=ON`, the 1.5m baking preset, and `PodishBootProfile=true`;
a second publication adds the explicit persistent-WebGPU device entry
point. Both builds succeeded. The existing software device method and
temporary hardware display entry point are unchanged.

| ANGLE module | Wasm SHA-256 |
|---|---|
| 0031 (fixed reference) | `8b1acf9aa125cc4f7c2d3719e17110d51cf5096170e013971f6859b1953cd6e0` |
| 0032 (incremental candidate) | `a5016e0790a2c4da9592c2bfdea9d0b3fe677468d7ed707d4612eee572fd358f` |
| 0033 (incremental candidate) | `82dcfaac39d3df5fe5d852639149f8b45de9bd87e12b42e3eb1ac752e5103dcd` |

The candidate link uses APFS-cloned 0031 Wasm objects, Emdawn library and
Emscripten SDK; only the two changed ANGLE translation units were
recompiled, from copies of the exact 0031 source with the patch applied.
`fan-build/build-incremental.sh`, `fan-build/build.log`, module hashes
and the forward/reverse patch application checks are retained. No binary
or original resource is committed.

## Luanti: real GLES2 triangle fans discarded

Fresh 0031 trial `luanti-0031/`: install RC=0, Activity process started,
then the guest's RenderThread blocked waiting on a delivered system_server
Binder transaction (code 23, receiver TID 1282 waiting on syscall 422).
Host app deadline elapsed, `BLOCKED_AT_LAUNCH`; no rendering verdict
from that first launch.

Independent retry `luanti-0031-retry/`: diagnostic-only log tags from the
existing S03 adapter and a 20-second post-install idle period; unchanged
APK and 0031 Wasm. Real install and launch succeed, all 586 assets are
extracted, font paths and menu_header are loaded, actual renderer is
OpenGL ES 2.0 ANGLE WebGPU. Reviewed `scene-00.png`: blue sky and cloud
geometry, an Android resize hint, **no visible title/tabs/buttons**.
No guessed game input. The former missing-opcode markers are absent.

A further trace in `luanti-0031-trace/` records invocations already
issued by the real guest, without injecting GL error queries or changing
draw data. Context 11 submits `glDrawArrays(6,0,4)` twice with real
client-array staging (312 and 464 byte payloads), preceded by
attribute locations 0, 2 and 4 (stride 40), texture uploads and
`glUseProgram`. Mode 6 is `GL_TRIANGLE_FAN`. Read-only source audit
shows the 0031 WebGPU backend deliberately returns Continue without
drawing for this mode (all drawArrays/drawElements entry points), and
the streaming path is unimplemented. This explains why cloud geometry
(triangles) is visible yet menu rectangles (fans) are not. The later
instrumented trace end screenshot is black; it is not used as a
successful visual gate.

The independent `run-webgpu-triangle-fan.py` executes real Chrome/Dawn
draws into an FBO: GLES2 client array, GLES3 VBO, indexed EBO with
nonzero offset, and restart-separated fans. On 0031: **0/4 PASS**, all
20 sample positions black despite GL error 0. On 0032: **4/4 PASS**,
all 20 positions exact RGBA (0,255,0,255), zero GL/validation errors.
The fix emits absolute uint32 triangle-list indices, honors nonzero
first, indexed input and primitive restarts, and uses the existing
streaming index buffer and deferred binding. It does not rewrite guest
VAO/EBO state. The existing flat last-provoking-vertex limitation is
not changed. This is measured backend repair, not yet a final actual
Luanti menu verdict.

## Godot Squash: measured remaining 3D discrepancy

Fresh 0031 diagnostic application admission `godot-0031/` exited 0,
`ADMISSION_ONLY`, actual game GLES3 context. Reviewed
`end-admission.png`: four columns, Score: 0, white retry prompt; no
claim that the game-over frame contains a surviving player. The ground
is dark/brown. Native reference is the actual
`validation/final/godot/scene-00.png` from the earlier native reentry
track, a gray ground with column shadows. Sample at (100,100):
Browser RGB (40,32,23), Native (141,141,141); at (270,50):
(39,31,22) vs (141,141,141). This is not a simple display screenshot
brightness assumption.

New precise 0031 diagnostic pixel probes rule out several simple
hypotheses:

- sRGB8_ALPHA8 render/ReadPixels: 0.25 linear -> (137,137,137,255).
- One VBO with position stride 12, normalized u16 normal/color stride
  8 at a different absolute offset, as observed in Godot: exact
  (0,128,255,255).
- Separate scene/light std140 blocks at binding points 2 and 7, vec3
  + float, struct array, matrix, bool, dynamic selection: exact
  (128,64,32,255).
- External asymmetric depth-only draw plus comparison sampling on
  two vertical locations: exact (0,255,0,255).
- External GLES2 2D shader resembling the real Luanti renderer,
  orthographic projection, BGRA swizzle, client and VBO: exact
  (128,64,32,255), for non-fan mode.

All returned GL error 0. The first three are integrated into the
expanded WGSL probe, 11/11 on 0031. They do **not** establish full
Godot shader/lighting parity; real directional shader systems,
normal orientation, resource updates, and render passes remain
candidate areas. The captured diagnostic shader POST stream has
14 failed POST messages, so it is not a complete capture. No
speculative color compensation is applied.

### 0033: framebuffer winding and normal-facing regression

The actual Squash scene uses a default untextured BoxMesh ground,
a directional light with shadows, and a procedural sky. In the
recorded real fragment shader, a back-facing fragment negates the
interpolated normal:
`if (!(ANGLE_input_global.gl_FrontFacing_)) { (_unormal) = (-(_unormal)); }`.
ANGLE's bottom-origin offscreen FBO and top-origin imported window
apply opposite vertex Y signs, but 0031 passed the same GL front
face directly to the WebGPU pipeline for both. This is an observable
backend mismatch with direct relevance to the scene's lighting.

The coordinator approved a short standalone probe with no Android
guest while the Native timing trial was active. On 0031, exact CCW
triangle pixels are red (back facing) in the user FBO and green
(front facing) in the imported window. The target-switch probe fails
at its initial FBO pixel. **1/3 PASS**, zero WebGPU validation errors.
0033 derives the effective pipeline winding from the same current
framebuffer/clip-origin Y sign as the vertex shader; the packed
pipeline state changes only when necessary. The two changed C++
translation units were incrementally recompiled in the cloned 0032
graph (no full parallel compile). The first include-overlay build
failed because it selected the old void setter declaration; the
corrected include path builds successfully.

On 0033, **3/3 PASS**: CCW FBO front-facing color green, back-face
culling still green, explicit CW classification red; window green
with and without back-face culling; in one context FBO → window → FBO
all green without glFrontFace changes. Zero validation errors.
The precise Chrome logs are `facing-probe/red-integrated.log` and
`green-integrated.log`. This is a verified semantic repair and a
strong candidate for the missing light, not yet a measured real
Godot visual parity verdict. Actual Luanti and Godot tests remain
subject to the coordinator's serial system-emulator schedule.

## Baseline P03 and STK

0031 `p03-0031/` completed actual producer lifecycle 60+1+60,
strictly monotonic sequence, three exact pixel QA gates 3/3, real
canvas input delivered, guest-control fallback false. All three
actual checkpoint PNGs were opened and reviewed. Whole-display
submitted/completed 459/459 is not per-app presented frame rate.

STK `stk-0031-retry/` after a loading-screen-only first trial used
the opt-in no-input refresh capability. The actual resolution warning
is present, `Your screen resolution is too low to run STK.`. One
reviewed real canvas tap (270,213) reaches Android's input dispatcher;
the app does not respond. The next two requested taps are correctly
rejected by the unchanged-region guard and are **not** delivered.
The actual ActivityManager ANR reports waiting 100006 ms for that
MotionEvent DOWN. Runner `FAIL_APP_ANR`, no actual main-menu input,
track/race or gameplay result is claimed. This trial occurred during
host resource contention; a separate serial retry is required
before attributing the failure solely to the app/renderer.

## Test hygiene (0031 and 0032 candidate stage)

Sequential .NET with isolated SDK, slash-free TMPDIR,
`--disable-build-servers`: SilkFS 14, Fiberish 2622 (+1 existing skip),
X86 3277, PerfTools 32, Pulse 53, Wayland 49, Browser ES3 wire runner
all exit 0. Python unit discovery: GLES 18, Android 26, games 74;
frontend Node 9. Focused 0031 real Chrome probes also pass: Godot ES3,
WGSL 11/11, legacy luminance 2/2, sampler-array, vertex attrs 7/7,
inspector smoke. Candidate 0032 targeted triangle fan 4/4.
Final-module full regression is separate from these baseline gates.

## Shattered Pixel Dungeon 3.3.8: 0031 HOME/HOT and Q03

The actual 0031 trial `spd-0031/` was run with
`--q03-scheduled-home-heartbeat 55 --q03-warmup-seconds 15
--q03-sample-seconds 60 --q03-repeats 3`. Reviewed title/Warrior selection,
first floor, then two real canvas taps. In scene 05 → 06 → 07, the
hero stays centered and the room/staircase shifts left by one tile on
each tap. The scheduled pre-HOME capture confirms this actual floor.

At heartbeat 55 the **guest shell** performs KEYCODE_HOME (RC=0),
not a Browser navigation gesture. Actual launcher screenshot
`q03-scheduled-home.png`; 30 guest seconds hold; guarded
`am start -W` returns HOT, TotalTime 1196 ms, WaitTime 1239 ms.
The lifecycle parser observes foreground → HOME → foreground,
pause callback, stop callback and new resume callback. Actual
`q03-reentry-warmup.png` and scene 11 are the same first dungeon
room, not the title or launcher. Two further guarded canvas taps
(sc. 11 right, sc. 13 up) are delivered by the host after HOT; the
subsequent reviewed scene 12–14 does **not** prove another tile
movement. Thus pause/stop/HOT/room restoration passes; post-HOT
interaction remains unclosed.

The three timed static-floor windows complete mechanically; actual
warmup 15.524 s and elapsed windows 61.236/60.790/61.003 s.
The exact app BLAST layer history returns 1260/1307/1285 observed
unique positive actual timestamps inside their windows, **all three
windows unavailable for FPS** because the histories are not strictly
increasing. Independent read-only audit of
`q03-present-history.csv` finds 176/182/200 adjacent equal timestamp
pairs across polls (zero decreasing pairs; overlapping polls are
not distinct frames). Example first-window consecutive desired
816691515000 and 816762650000 map to the same actual 816772656981.
The displayed scene includes idle animation but not sustained active
movement, so this is not a gameplay FPS benchmark. The HWC
`Presented Android frame ... via WebGPU` counts whole-display
submissions; Browser queue completion is not physical scanout, and
neither those counts nor a canvas screenshot polling rate can
replace the invalid per-app timestamp evidence. No parser weakening,
timestamp sorting or synthetic FPS are applied.

## Unciv: 2 GiB persistent WebGPU first boot

Existing device profiles mount OPFS SilkFS but only select the software
display, while the existing hardware entry point did not accept a
persistent volume. The new explicit `StartAndroidDeviceWithWebGpu`
worker method leases OPFS through the same existing storage interface,
then initializes the actual WebGPU display and invokes the corresponding
managed export. It requires a data volume ID and forbids direct calls to
the token-bearing exports. Default software and legacy temporary
hardware APIs are unchanged.

`unciv-cold/` uses one loopback origin, dedicated Chrome profile and
volume `unciv-round6-cold`, with quota 2147483648 bytes. Real guest df
reported 2097152 KiB capacity (2316 used, 2094836 available) and real
PackageInstaller installed the fixed signed Unciv 5.0.5 successfully.
The manually reviewed game setup shows Tiny/Pangaea and exact
seed 49301 in `qa-first/scene-30.png`. Random civilization selected
India; after real canvas actions the Warrior moves one tile and a
Settler creates Delhi. `scene-47.png` shows Delhi population 1,
turn 0 / 4000 BC, Warrior 1/2 moves remaining. The in-game menu's
actual Save game dialog names `India - 0 turns` (scene 49); the
subsequent actual scene 50 returns to the same city map.

The guest independently enumerates non-autosave files and runs
`sync`, then hashes the same stable file. Actual marker group
`COLD_SAVE_SYNC_BEGIN/END`:

```
4160e595563d6e1f49aacff079ebfacf09d9c598f94eb527daea5875f26d86e3  /data/media/0/Android/data/com.unciv.app/files/SaveFiles/India - 0 turns
```

The coordinator imposed strict single-Chrome scheduling while
another already-running SPD trial completed its three measurement
windows. The first Unciv runner bound first stop directly to the next
Chrome launch. The 1800s first boot review deadline elapsed before SPD
closed. The guest had synced the file but there is **no acknowledged
clean first stop**. The code now supports explicit `--first-only` and
`--cold-only` phase splitting and refuses unacknowledged-stop recovery
unless `--allow-recovery-without-stop` is deliberately specified.
The original save, origin, quota, hashes, profile, and cold-only
overlay (no APK and no install command) must match.

After the SPD process and first Chrome context fully exited, the
approved single-instance recovery used the original profile and
identical loopback port. The cold guest script does not contain
`pm install`; `COLD_PACKAGE_PRESENT` and the identical SHA-256
are observed **before** the app is launched (START_RC=0). No APK
exists in the cold diagnostic overlay. Reviewed actual screenshots:

| Evidence | Observation |
|---|---|
| `qa-first/scene-50.png` | Delhi, turn 0, selected Warrior 1/2; after manual in-game save |
| `qa-cold/scene-00.png` | Main menu after fresh worker and cold boot |
| `qa-cold/scene-01.png` | Actual Load game list contains India - 0 turns |
| `qa-cold/scene-02.png` | Selected manual save and its timestamp, actual Load button |
| `qa-cold/scene-04.png` | Loaded Delhi population 1, turn 0 / 4000 BC, same map |
| `qa-cold/scene-05.png` | Restored Warrior 1/2, XP 0/10 and same resource state |
| `qa-cold/scene-07.png` | Warrior moves one more tile south, explored region changes |

The cold recovery guest repeats the stable save hash, then sends stop
control (exit acknowledgement 1, followed by worker termination and
page/profile closure). Recovery runner exits 0, `result.json`
explicitly records `first_clean_stop: false`,
`status: recovery_only_unclean_first`. This closes the **actual
manual-save recovery and continued interaction** experiment, not the
requested initial clean-stop cold-loop gate. The latter needs the
new separated phase runner or an independently reviewed clean first
stop repetition.

## Final 0033 module and real-game validation

The final incremental build additionally unmaps the indexed fan's CPU
readback buffer explicitly, matching the vertex streaming readback
lifetime. The one changed C++ unit was recompiled and the Wasm relinked.
Final artifacts in `fan-build/module-0033-final/` and
`wwwroot-module-0033-final/angle-webgpu/`:

| Artifact | SHA-256 |
|---|---|
| Wasm | `4bfc1d87bc55e045a193d6fa9eb8c896cb03f4829616e3510eaa8036f1224f2c` |
| JS loader | `729c9b44580c8b104817c76d67d37fd5425a5a00d94e101c232e21261c74ca90` |
| Commands | `25d4cf6e52ffe73ccb672bd24ba55f77b09780fe58591cd3f2953aba08bea2cd` |

All eight standalone Chrome regressions ran serially against these
exact artifacts: triangle fan 4/4, facing 3/3, Godot ES3 14 cases,
Godot WGSL 11/11, inspector, legacy luminance, sampler-array, and
vertex attribute probes. All eight exited 0; raw results and per-run
exit markers are in `final-probes/`.

### Luanti: final real menu still blocked

Three serial final-module trials were attempted without other Android
guests or a full compiler running:

- `luanti-0033/`: installation succeeds, but Activity start waits on
  guest Binder code 24 (transaction 16376, receiver TID 1266 on syscall
  422). The owned trial was stopped after the guest's start deadline;
  `operator-abort.json` records the observed wait. No render verdict.
- `luanti-0033-retry/`: after 60 s post-install idle, guest Binder
  code 23 blocks again, and the bounded trial exits 1.
  `end-admission.png` is launcher wallpaper.
- `luanti-0033-prime-cold/`: independent persistent 2 GiB install,
  sync and acknowledged clean stop, then new worker, no APK in the
  cold overlay, and package-presence proof. Cold Activity start
  returns 0, extracts all 586 assets, initializes actual GLES2 ANGLE
  WebGPU and fonts/menu Lua; Activity reports focused and drawn.
  Guest GrallocUploadTh (pid 323) nevertheless receives SIGILL at
  0xCF33CDE4 before the app is visible. All captured screenshots,
  including `qa-launch/end.png`, show the launcher wallpaper.
  Runner exit 0 does not imply visual success.

The original real fan draw loss is confirmed and repaired at the
backend pixel gate; the final actual Luanti title, tabs and button
text gate remains unverified. No guest-core or graphics changes were
made to suppress these independent admission blockers.

### Godot: active 3D lighting repaired, retry overlay not accepted

`godot-0033/` returns admission exit 0, with no matching WebGPU
validation error. Personally reviewed actual active screenshots
`early-13.png` and `early-14.png`: ground now white, orange player,
blue enemies, four orange columns, Score: 0. This matches the actual
Native active screenshot `validation/final/godot/scene-05.png`
(white ground). It validates the 0033 facing fix on the real scene.

However, the final game-over frames `early-18.png` and
`end-admission.png` retain a white ground and black columns, with
the white retry text no longer readable against the ground. Native
game-over ground is RGB (141,141,141), consistent with the APK's
Retry ColorRect alpha 0.447059 over white. A separate actual WebGPU
pixel probe produces exact (141,141,141) for conventional alpha
blending with both RGBA8 and RGB10_A2 user FBOs; RGBA16F is incomplete
and was not the target configuration. See
`godot-overlay-probe/result.log`. The active directional lighting
gate passes; full game-over visual parity does not. Additional
Canvas shader/pass evidence is needed rather than speculative
color or blend compensation.

### P03: final complete pixel gate

`p03-0033/` exits 0 with
`PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`: 60+1+60 actual producer
frames, strictly monotonic sequence, checkpoint pixel QA 3/3 and
real canvas touch with no guest-control fallback. The three actual
PNGs (phase1, touch, phase3) were opened and reviewed.

### Unciv: final 0033 clean-stop / cold-load gate passes

The independent final-module trial `unciv-clean-0033/` starts from an
APFS clone of the prior disposable QA profile **after** the recovery
worker's acknowledged stop. The original setup (seed 49301, 2 GiB
OPFS SilkFS, Delhi and its Warrior) and original evidence remain
unchanged. On the same final module and loopback origin:

- Phase 1 cold boots, verifies installed package and original save
  hash without reinstalling, and loads the original manual save.
  Reviewed `phase-1/qa-cold/scene-07.png` shows Warrior 1/2.
  Actual canvas taps choose another tile and movement arrow
  (scenes 08–09). Scene 10 shows Delhi population 1, turn 0 / 4000 BC,
  Warrior 0/2, XP 0/10, expanded explored region.
- Actual game menu, Save game, Android keyboard input and distinct
  filename `India - 0 turnsx` are reviewed in scenes 11–15.
  Scene 16 shows the post-save map; guest sync and stable SHA
  markers at guest time 14:33:23 verify a new file while preserving
  the previous one. Explicit stop acknowledgement 1 and worker
  termination are persisted in `phase-1/qa-cold/stop.json`; Chrome
  fully closes before the next process.
- The first observer dropped a continuation line when kmsg grouped
  two SHA records into one console message; it failed closed after
  the acknowledged stop rather than launching a second phase.
  The complete raw guest output is retained, and its fully bounded
  marker group is independently parsed into
  `phase-1/recovered-save-hashes.json`. The narrow parser fix and
  regression test retain only properly formatted guest data SHA
  continuation lines. No saved bytes, screenshots, or original
  stop/hash evidence were modified.
- Phase 2 uses a new Chrome process/context and new worker, mounting
  the **same** persistent cloned OPFS (not an image of a new app
  installation). Guest package presence and both file hashes pass
  before Activity launch; START_RC=0, actual game main menu.
  Scenes 01–02 show and select the new distinct manual save with
  its guest timestamp 2026-12-07 14:33. The operator clicks the
  actual Load button, not Resume/autosave.
- Scene 04 shows restored Delhi population 1, turn 0 / 4000 BC;
  scene 05 shows Warrior 0/2, XP 0/10 and the expanded terrain,
  matching phase 1 scene 16. Actual subsequent canvas actions open
  Delhi's construction screen (scene 08), and scene 10 shows a
  Scout as current construction (four turns), demonstrating
  continued gameplay rather than a static display.
- Both manual hashes remain unchanged at the final sync. The
  second stop also receives acknowledgement 1 and terminates
  the worker; phase-2 runner exits 0 and `result.json` records
  `OPERATOR_REVIEWED_CLEAN_COLD_LOAD`.

New save SHA-256:

```
a57abf4536f7541c3fddab2672bc639df1b614ad44d43954be82cabc5daa3261  /data/media/0/Android/data/com.unciv.app/files/SaveFiles/India - 0 turnsx
```

The final experiment closes the real in-game manual save, guest sync,
acknowledged clean stop, cold same-volume load and continued operation
gate. It complements (does not retroactively relabel) the original
0031 seed/city creation and recovery trial. The complete compatibility
flag is still false because this is a specific storage/gameplay gate,
not an exhaustive app certification. Optional Native overlay-SilkFS
cold repetition was not performed by this track.

### Remaining real-game gates

STK and SPD evidence above is from the 0031 baseline, not the final
module. STK's resolution warning/ANR prevented menu progression;
SPD's restored first floor is verified, but post-HOT extra movement
is not. Final 0033 STK/SPD smoke was not repeated in this time window.
No race, additional SPD step, or final full-game pass is claimed.

## Final regression and hygiene

All suites below reran sequentially **after** the last Chrome process
closed, using the cloned .NET SDK, slash-free TMPDIR and
`--disable-build-servers`. All exit markers are 0 in
`final-dotnet/` and `final-unit/`:

| Suite | Passed | Skipped |
|---|---:|---:|
| Fiberish.SilkFS.Tests | 14 | 0 |
| Fiberish.Tests | 2622 | 1 (existing native image restart skip) |
| Fiberish.X86.Tests | 3277 | 0 |
| Podish.PerfTools.Tests | 32 | 0 |
| Podish.Pulse.Tests | 53 | 0 |
| Podish.Wayland.Tests | 49 | 0 |
| Browser ES3 wire console runner | 19 checks, exit 0 | 0 |
| Python GLES | 18 | 0 |
| Python Android | 26 | 0 |
| Python Android games | 75 | 0 |
| Node frontend | 9 | 0 |

The final standalone Chrome gates and real P03 pixel gate are recorded
above, not inferred from unit tests. The final module and original
input digest manifests are external; no Wasm, APK, tar or guest disk
image is committed. Repository diff whitespace checks pass against the scoped delivery.
The staged diff and 29 guest logs/scripts return `CLEAN_NO_HOST_INFO`
in `final-host-info.log`.

## Round 7: default 960×540 device and targeted follow-up

The device contract now defaults to 960×540 landscape (540×960
portrait), in `spec/android/device-v1.json`; both the managed device
boot arguments/Wayland server and the frontend canvas use that
contract. The Swift preview's generated contract is synchronized.
Memory, DPI, requested FPS and renderer selection are unchanged.
Existing explicit Native 540×320 fixtures remain 540×320 for
historical regression comparability. Browser scenario geometry,
touch mapping, P03 checkpoint bounds/pixels and the disposable
cold-save harness now derive or verify the new physical resolution.
Commit `2ad5a930` is the resolution change, `6d4ee404` clarifies
fixture documentation and `0ebaf41e` adds an opt-in bounded longer
operator-reviewed scene.

Fresh Browser publication with the same boot profiling and JIT
settings exited 0. All new evidence for this round is under
`/private/tmp/podish-browser-round7.GsPqQK/`. The initial runtime
`publish/wwwroot/` uses the exact previously verified 0033 Wasm.
The Android device profile test filter passes 24/24; Python Android
26, GLES 18 and games 77 after the new bounded-step test, Node frontend
9, and generated Swift contract checks pass. Actual Godot, STK and
SPD screenshots and guest geometry establish 960×540; this is not
a CSS-only enlargement.

### Godot: actual WebGPU Inspector identifies texture content loss

The first targeted 0033 Inspector run obtained an actual game-over
capture (50,364,136 bytes, two presents) but triggered its putative
active capture on Android splash; that capture is **not** active
gameplay evidence. The corrected trial `godot/inspector-0033-v2/`
requires the actual Godot Canvas shader, Activity START_RC=0, and
consecutive actual arena screenshots before arming active capture.
It retained independent active (46,575,496 bytes) and game-over
(56,726,272 bytes) WGPUCAP files. The active and game-over screenshot
triggers are early-14 and early-15 respectively. The full pinned
Inspector bundle is initialized in the copied ANGLE worker only,
not in production. The trace follows ordinary GPU calls.

First actual game-over capture: 1171 commands, 13 render passes,
79 draws. Canvas draws include Score, the six-vertex Retry
ColorRect, and text. The ColorRect draws target `rgb10a2unorm`
texture 4951, with src-alpha / one-minus-src-alpha blending,
no culling and write mask 15. Their WGSL samples group 1 binding 5.
4×4 RGBA8 texture 29462/29735 is all-zero in captured payloads,
rather than the white texture needed for the rectangle. Texture
29735 is recreated during the capture with no subsequent transfer.
The corrected trace independently establishes real GLES context 7
texture 1: uploaded 4×4 white mip chain, MIN_FILTER LINEAR (9729)
→ LINEAR_MIPMAP_LINEAR (9987), MAX_LEVEL 0→1000, immediate 3-level
WebGPU texture creation during glDrawElements, MAX_LEVEL 1000→0
and repeated cycles without re-upload. Actual captured arena
texture payloads confirm that the white ground already exists
before host presentation. The retry issue is not a canvas CSS
brightness or basic blend-state problem.

The standalone ES3 probe reproduces precisely the storage loss on
0033: initial valid populated white base/green mip2, narrow and
re-raise GL_TEXTURE_MAX_LEVEL, green becomes zero; a base-only
allocation expanded to three mips loses its existing white base.
Both failures have exact zero pixels and zero WebGPU validation
errors. `godot/mipmap-probe/baseline.log` is RED.

Patch 0034 (`bcf2e44c`) distinguishes actual physical mip allocation
from the GLES logical sampling range, preserving defined old
uncompressed single-sample levels through a retained GPU handle
and ordered texture-to-texture copy. Incompatible new definitions
do not restore stale contents. No CPU readback, app-specific
color correction, or shader substitution is introduced.
The focused 8-case exact-pixel suite also checks logical base/max,
disjoint ranges, pending subimages, compatible/incompatible
redefinitions, and generate mip behavior. 8/8 GREEN. The final
build recompiled all 16 translation units affected by the changed
headers and linked from an independently cloned 0033 graph;
the SHA is bit-for-bit identical to the interim two-unit build.
Forward/reverse patch check reconstructs the exact compiled files.

Final candidate SHA-256:
`e8a2c39965e6d7983b855c67c5409add2d244080845faa35b48d76ba76ee15e3`.
Artifact directory `godot/wwwroot-module-0034-full/`. All eight
established standalone Chrome suites and all eight focused
cases exit 0 in `godot/final-probes/`. Actual final Godot visual
and input acceptance is separate from these semantic tests.

### STK/SPD 960×540 and shared input nonresponse

STK `gameplay/stk/` no longer displays the low-resolution warning.
Actual rendered first-run control-selection dialog, scene-01,
shows a selected steering wheel; exactly one guarded real canvas
tap on visible Apply (480,414) is sent. It remains unchanged,
and Android reports a MotionEvent DOWN (480.5,414.5) timed out
after 100013 ms. No repeated blind tap. Runner exit 1,
`FAIL_APP_ANR`; no race or gameplay gate.

SPD `gameplay/spd/` reaches the actual first floor; two reviewed
canvas moves shift the map-relative stairs and guidebook by 32
pixels apiece. Predeclared guest-shell HOME tick 55, 30-second
hold, genuine pause/stop and am start -W HOT (WaitTime 1485 ms),
then same first floor with exact restored position. Three actual
60-second timing windows were completed, with complete in-window
unique timestamps 1310/1324/1324, 39/40/41 polls and exact complete
row counts 4953/5080/5207. Equal adjacent timestamp pairs
251/204/208, no decrease. Four marker prefixes were truncated in
guest kmsg, so the strict Q03 parser is UNAVAILABLE, not a pass,
and no FPS is synthesized. A third, post-HOT actual guarded tap
(512,270) is unresponsive until ANR 100008 ms; the dim post-ANR
capture shows delayed 32-pixel movement. The movement therefore
occurred but clean responsive interactivity did not pass. Runner
exit 1, `FAIL_APP_ANR`.

Both games' Android input dispatch reports the actual expected
DOWN coordinates. Both process leaders enter mapped syscall 422
(futex_time64, guest libc+0x4df60) from prior epoll_pwait (mapped
319, libc+0xa33b8): STK after the Apply and SPD immediately after
HOT. The latter remains in that wait throughout measured windows,
returns to epoll before the ANR and visibly reacts late. This is
a shared wait signature, not proof of which futex owner/lock or
subsystem is causal. The evidence is recorded in
`gameplay/{stk,spd}/operator-evidence.json`,
`anr-extract.log`, and SPD `q03-partial-audit.json`.
Further focused guest stack/ANR and futex owner diagnostics have
been referred to the system/core coordination path rather than
speculative Browser input compensation.

### Luanti: finer ISA admission diagnosis on 0034

The independent 960×540 persistent cold run `luanti/` uses the final
0034 candidate, cloned prior disposable installed OPFS, no APK or
reinstall, and added read-only prelaunch SystemUI maps. The matching
fatal SystemUI SIGILL recurs at guest PC `0xD413CDE4`. The actual
executable map is `d4000000-d44fc000 r-xp offset=0x200000 inode2443 MMAP2`;
the file-relative position is 0x33cde4. Scanning the pinned rootfs ELFs
for the executable PT_LOAD offset 0x200000 and page-rounded length
0x4fc000 yields a unique candidate `/system/lib64/libhwui.so`.
At that position the AArch64 word 0x6e71b431 decodes to
`sqrdmulh v17.8h,v1.8h,v17.8h`. The mapping label is generic MMAP2,
so this identifies the candidate by executable geometry, not a named
symbol. Read-only audit found no matching SQRDMULH implementation in
tracked Fiberish.X86. The same low-20-bit fault PC occurred on 0031
before the fan/winding changes.

Activity start returned 0, but ActivityManager kills Luanti as
restartActivityProcess and removes its Activity. Later guest focus
heartbeats and actual observed-0207/0217.png show Launcher3, not Luanti.
No gameplay input was attempted. The interrupted owned runner failed
to acknowledge stop, so its disposable test Chrome and runner were
terminated (exit 143); no clean-stop claim, original OPFS untouched.
The ISA candidate and rootfs evidence were passed to the coordinator,
without making speculative graphics or core changes. The final actual
Luanti menu and world gate is still blocked.

### 0034 final Godot actual visual and retry: PASS

`godot/inspector-0034-final/` is the actual reviewed 960×540 trial
on the 16-TU 0034 module. `operator-accepted-result.json` records
`VISUALLY_REVIEWED_ACTUAL_GODOT_ACTIVE_GAMEOVER_RETRY_PASS`, runner
exit 0. Early-14 shows the active white ground RGB 255, orange
player, blue enemies, four orange pillars, Score 0. Early-15/16/28
show the gray game-over floor RGB 141 (same as Native) and fully
legible white Press Space or Enter to retry text. The operator
visually reviewed these frames before the scheduled focus-checked
guest shell Android KEYCODE_ENTER (RC0), not a canvas touch.
Early-29/30 show a fresh actual active game with player and enemies;
early-31 shows subsequent death and restored gray retry overlay.

The final actual game-over Inspector capture (53,612,320 bytes,
2011 commands, 20 passes, 132 draws) confirms ColorRect draw
ordinals 985/1990 bind RGBA8 texture 5980, payload 19 all opaque
white, selected logical base 0 / count 1. The actual RGB10A2
target 5460 payload 10/11 contains gray floor RGBA 141/141/141/255
before presentation. Active capture (21,769,248 bytes) contains
the composed actual arena but not a full game pipeline; the
corrected 0033 active capture above supplies that pipeline evidence.
Inspector resource lifetime advisories are not Dawn rendering
validation errors. No broader game certification is implied.

## Joint mainline integration: 0035

The coordinator merged the independent CPU/graphics repair and
renumbered its NPOT patch to 0035 in mainline `92d6328b`. The
Track 4 merge `dec79a5e` preserves 0034 and applies 0035 after it;
the reverse patch loop removes 0035 before 0034. The only conflict
was the patch-list build script. Mainline includes the AArch64
SQDMULH/SQRDMULH implementation and conformance tests, GLES2
`glDrawRangeElements` client-array routing, and the NPOT extension
advertisement. Other mainline repairs are not attributed to Track 4.

Joint build/evidence is in `joint-0035/` below the Round 7 directory.
The exact 16-TU 0034 object graph was cloned, 0035 applied in the
private source overlay, and only `wgpu_utils.cpp` recompiled and
relinked. The 0035 patch forward/reverse roundtrip is exact. Joint
ANGLE module hashes:

| File | SHA-256 |
|---|---|
| Wasm | `163cafa59756325b91e67b227c8685f00d6b0ec8aac1fd4abb6e44d413459471` |
| JS loader | `729c9b44580c8b104817c76d67d37fd5425a5a00d94e101c232e21261c74ca90` |
| GLES commands | `25d4cf6e52ffe73ccb672bd24ba55f77b09780fe58591cd3f2953aba08bea2cd` |

Fresh merged Browser publication exits 0, exact runtime
`joint-0035/publish/wwwroot/`. The new AArch64 native object was
actually rebuilt and libfibercpu.a relinked: Ninja dependency
evidence names both changed vector headers. Published dotnet.native
Wasm SHA-256 is
`591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e`,
distinct from the prior 0034 runtime's
`40ecbc3a6d2fe27b45979d1ffb49302cb7e3adaf10e8d27fd71be83f5ade5bb4`.
The published GLES JavaScript is byte-identical to the merged
source with GL_OES_texture_npot and glDrawRangeElements. Build,
dependency and digest evidence retained in `joint-0035/logs/`,
`isa-build-evidence.txt`, `dotnet-native-old-new.sha256`.

Ten serial real Chrome standalone suites all exit 0:
NPOT 2/2, focused retained-mip 8/8, Godot ES3 22/22,
Triangle fan 4/4, facing 3/3, WGSL 11/11, legacy luminance
2/2, sampler-array 5/5, vertex attributes 7/7, Inspector
smoke (51 commands, zero validation errors). Exact logs
and exit markers are in `joint-0035/probes/`.

### Joint 0035 Luanti actual menu and settings: PASS

Fresh signed APK installation in `joint-0035/luanti/trial/`,
original lifecycle image and clean disposable guest, physical
960×540. WebGPU first target, BOOT_READY, install RC0 at host
T+202.258 s and START_RC0 at T+208.824 s. Actual resumed and
focused GameActivity; three SCENE_READY markers, no related
fatal event or shared platform fault, no observed SIGILL,
Binder launch hang, ANR, or matching WebGPU validation error.
The reviewed `scene-00.png` shows actual pixelated Luanti logo,
gear icon, Start Game/Join Game/Content/About tabs, both
paragraphs and Install a game button, with cloud background.
The Track 4 lead independently opened the full-resolution
PNG. It is not a launcher wallpaper or blue-only viewport.

One guarded real canvas tap at (765,113) on the visible gear
at T+292.434 s matched the static 8×8 target region. The next
actual `scene-01.png`, independently reviewed, shows the Settings
window: clickable categories, language dropdown, font and GUI/HUD
scaling fields, search and Back. Both menu and interaction gates
therefore pass. The runner exits 0 `ADMISSION_ONLY` with
operator_finished true; this is deliberately not blanket game
compatibility certification. The stock APK explicitly says no
game is bundled. No network/download/install or world creation
was attempted.

### Joint 0035 Godot visual/retry: PASS

The independent actual 960×540 trial `joint-0035/godot/`
uses the same joint runtime and signed Squash APK. Install and
START_RC0, renderer confirmed, no observed SIGILL/ANR/WebGPU
validation error. Two independent meaningful Inspector
captures, active.wgpuc (41,783,128 bytes) and gameover.wgpuc
(51,432,840 bytes), are armed using real shader and screenshot
evidence; no splash trigger. Actual early-12/13 show white
floor, orange player, blue enemies, orange columns and Score 0.
Early-16 gray game-over ground is exact RGB 141 on six sample
points, white retry text fully legible. Reviewed before the
scheduled focus-checked Android KEYCODE_ENTER at T+252.732 s,
RC0 T+253.344. Early-29 shows new active arena, white floor,
orange player and three blue enemies; early-30 shows repeat
death, gray 141 and white retry prompt. The Track 4 lead
independently inspected early-12, early-16 and early-29. The
keypress is guest-shell input, not a canvas touch. Runner exit
0. This demonstrates no regression of the actual 0034 repair
under the 0035/ISA/NPOT merged build.

The joint captured active frame contains full actual 3D rendering
(638 commands, 13 passes, 39 draws), not merely composition:
pass ordinal 472 targets 960×540 RGB10A2 texture 4990, with
12 draws including draw 481, pipeline 5605/fragment shader
5594 using albedo, normal and directional lights. Canvas Score
pass 595/draw 603 uses pipeline 5738/fragment 5719. Six raw
floor samples in target payloads 9/10/12 are RGBA 255/255/255/255.
The game-over capture contains 2020 commands, 20 passes, 132
draws. Its ColorRect draws 969/1978 use ordinary alpha pipeline
5738, bind group 1 binding 5 views 21228/21548 of physical
4×4 RGBA8 texture 5510 with three mips, logical base 0/count 1;
payload 18 is opaque white. Actual target 4990 payloads 9/10
contain exact RGBA 141/141/141/255 on all six floor samples
and the decoded target shows legible white retry text.
`godot/analysis-active/audit.json`,
`analysis-gameover/audit.json` and
`operator-accepted-result.json` preserve the evidence.
Inspector-only GC resource lifecycle advisories are separated
from render validation; no Dawn/WebGPU rendering errors observed.

### Joint 0035 P03: PASS

The genuine `joint-0035/p03/` trial uses the original fixed
signed producer APK and the exact joint module/runtime. Actual
physical framebuffer 960×540; install/start RC0. The producer
reports consecutive strictly monotonic 60+1+60 frames.
Three independent actual checkpoint PNGs were opened and
reviewed by the Track 4 lead. All 3/3 center and barcode pixel
gates pass (center RGB 255/220/180, 89/100/194, and 21/38/30).
Real Browser canvas touch at (479,280) delivered, guest fallback
false; actual HOME and reentry complete. Runner exit 0 and
`independent-p03-audit.json` records `PASS_EVIDENCE_GATES`.
Whole-display submitted/completed 463/463 is not app FPS.

### Joint final regression and hygiene

After all test Chrome processes exited, the merged branch reran
the following in sequence with its isolated cloned SDK and
slash-free TMPDIR, using --disable-build-servers. All .NET suites
and Browser ES3 wire runner exit 0.

| Suite | Passed | Skipped |
|---|---:|---:|
| Fiberish.SilkFS.Tests | 14 | 0 |
| Fiberish.Tests | 2665 | 1 (existing native image restart skip) |
| Fiberish.X86.Tests | 3277 | 0 |
| Podish.PerfTools.Tests | 32 | 0 |
| Podish.Pulse.Tests | 53 | 0 |
| Podish.Wayland.Tests | 53 | 0 |
| Browser ES3 wire runner | 19 checks | 0 |
| Python GLES | 19 | 0 |
| Python Android | 26 | 0 |
| Python Android games | 77 | 0 |
| Python Vulkan | 2 | 0 |
| Python graphics/bridge | 15 | 0 |
| Python scripts/tests | 61 | 0 |
| Python LTP host unit tests | 28 | 0 |
| Node frontend | 9 | 0 |
| Node Browser touch queue | exit 0 | 0 |
| Swift generated contract check | exit 0 | 0 |

Python LTP was an additional host-only suite beyond the earlier
Android/Game/GLES regression. Its initial direct discovery produced
six host-side errors: the existing subprocess.check_output mock
returns str when Python 3.12 platform.platform() first probes its
host executable through the same mock. No LTP source differs
from merged mainline. A separate run initialized the normal
stdlib platform.platform() cache before discovery, keeping all
tests and assertions unchanged, and passes all 28 tests. Both
initial failure and successful rerun are retained in final-unit/.
In total, 6094 .NET passes/1 existing skip, 19 wire checks,
200 direct Python tests plus 28 LTP tests after cache initialization,
and 9 Node tests plus touch queue/Swift contract checks pass.

The 960×540 STK/SPD input ANRs above remain isolated Core
tracking items, not claimed fixed by the merged graphics/ISA
changes. No final joint STK/SPD timing/gameplay pass is
asserted. The 0033 Unciv cold-save gate is retained as verified
prior evidence, not relabeled as a joint 0035 repeat.

Logs and exit markers: `joint-0035/final-dotnet/` and
`joint-0035/final-unit/`; standalone probes and real joint
Luanti/Godot/P03 evidence use the same exact module digest.

`git diff --check 97de645e` and the Track 4 diff
against `92d6328b` both pass. The merged Track 4 diff and
16 guest-facing logs/scripts return `CLEAN_NO_HOST_INFO`
(`joint-0035/final-host-info.log`). No compiled artifacts
or guest disks are committed.
