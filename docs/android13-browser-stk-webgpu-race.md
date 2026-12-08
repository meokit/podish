# Android 13 Browser STK race rendering (Round 9 / C01)

Baseline: `43beb6ff` (Round 8 I03 input repair plus joint ANGLE 0035).
Branch: `fix/browser-stk-webgpu-race`. This is a Browser ANGLE WebGPU
functional compatibility experiment, not a change to guest scheduling,
security, validation, game assets, or game graphics settings.

Evidence root: `/private/tmp/podish-browser-round9-stk.XZiHeY/` (outside
the source tree; manifests, screenshots, console, WGPUCAP, build/probe
logs and temporary source copies). Round 7 and Round 8 evidence and
fixtures were used as read-only inputs. The normal runs use 960×540
actual guest/framebuffer geometry, disposable fresh installs and the
established CTS one-time immersive-tutorial preconfirmation. All
touches use the original UI, independently reviewed screenshots and
the exact 8×8 unchanged target-region check. No APK modification or
re-signing, graphics preset changes or synthetic shader replacements.
One test Chrome/guest at a time.

Input hashes, independently checked (`input-verify.log`,
`image-layer-verify.log`):

| Input | SHA-256 |
|---|---|
| STK 1.5 original APK | `e1f2f49152abfb8f3ed0ced47981e84096758bff9758563aa3b917111a2a3cbd` |
| Browser fixed image manifest | `c50eafcdb276bde91d7f933a9757f7a0638514cb95ed95845298aa0c98591d36` |
| SPD original APK | `f4d0323def2790a6709cea2405b0f492ccb23a853232846bbd70b339ac56bcf9` |
| Baseline ANGLE 0035 Wasm | `163cafa59756325b91e67b227c8685f00d6b0ec8aac1fd4abb6e44d413459471` |

## Baseline reproduction and actual Inspector evidence

`baseline/` and `baseline-capture/` use the Round 8 clean I03
publication, copied into separate trial serving roots; only the
opt-in Inspector initialization and capture controller differ from
normal runtime. Both fresh installs physically enter Singleplayer →
Tux → Novice Normal Race → Oliver's Math Class → Start Race (six
laps, three AI karts, no graphics change). The model is absent in the
Tux selection, and the actual race world is black although the
controls, racer icons and timer are visible. Eight real canvas taps
in each run. The first run reaches BOOT_READY T+163.882,
INSTALL_RC0 T+228.091, START_RC0 T+233.198.

First actual validation in `baseline/console.log`, T+326.270 s
(host monotonic clock): a 4×2048 RGBA32Float texture supports
UnfilterableFloat, but group 1 binding 1 expects Float. At T+326.296
the first 512×512 Depth24PlusStencil8 sample-type error occurs;
UnfilterableFloat|Depth does not satisfy Float. At T+326.316 a WGSL
vertex shader fails because its switch lacks a default. Errors on
invalid bind groups, render pipelines and command buffers follow
these independent first failures. RG32Float 1024×1 also fails
during actual race admission. The console contains the original
sequence, not only a deduplicated warning count.

The first diagnostic capture twice exceeded its 128 MiB cap and
was not saved; these two failures are retained in the first
console. A separate reviewed trial reduced the per-resource
payload limit and increased the bounded local capture receiver to
512 MiB; it captured **two actual presents**, not a synthetic probe.
The trigger is `baseline-capture/scene-11.png`, T+389.609 s;
the operator arms only after seeing real race controls and a black
world. The following `scene-12.png`, T+405.879 s, shows the live
Go/HUD and black world. The capture starts T+403.759 and ends
T+403.990, saves T+404.913.

| Evidence | SHA-256 |
|---|---|
| baseline-capture/scene-11.png | `cc40ec7c5fc21024c9b99b7986a26e85b71c40a475f07c526406eed70f99f392` |
| baseline-capture/scene-12.png | `aaa20f84ce63388046e0dd11b143c41bf11c0a8d1d4c6c46b54f21766212766a` |
| baseline-capture/race.wgpuc (268,983,264 bytes) | `c2383cfb6158375a14801cbb1dc4802ea32f8680ac0b03d8b1723b1ae8c21f74` |

The actual WGPUCAP v1 contains 3,872 commands, 150 beginRenderPass
operations, 52 draw and 12 drawIndexed operations and the recorded
resource history. The metadata alone is 221,801,143 bytes (above the
existing synthetic smoke parser's 128 MiB limit); the external
analysis reads the header, checks the independently enforced 512 MiB
bound, and resolves the original objects and commands. Inspector
GC advisories (168,647 buffer lifecycle messages) are not Dawn
drawing errors. Analysis files and actual captured WGSL are under
`baseline-capture/analysis/`; no shader source is edited in the game.

### 0036: float data textures and layout variants

The Inspector adapter reports float32-filterable, but the **actual
device** features do not contain it (device requests component
swizzle and Inspector timing only). The first matching historical
bind group 418671 resolves to layout 418662 and physical texture
418659 (4×2048, RGBA32Float, mip count 1, usage 23). The same
resource and program appear in actual race pass 1767: two RGBA8
color attachments plus depth/stencil, pipeline 418678 (triangle-list,
CCW/back culling, depth writes enabled, less-equal), vertex 21825
and fragment 21827, four vertex/instance streams plus uint16 index
buffer. Command 1775 binds group 937770. Binding 0 is sampler
937764, nearest min/mag/mip, clamp-to-edge U/V, anisotropy 1.
Binding 1 view 937765 is all-aspect 2D RGBA32Float, level 0/count 1,
array layer 0/count 1, usage inherited. Layout 418662 declares
Filtering + Float; bindings 2–5 are genuine filtered RGBA8 textures.
The actual vertex module uses `textureLoad` from
`ANGLE_texture_skinning_tex` to reconstruct the four weighted joint
matrices (`shader-21825.wgsl`, SHA-256
`1f883140186ec78e5708f7c386800527581fd6004029f5da36c994ee7438ba4d`).
Ten captured passes configure that skinning pipeline; the invalid
commands do not constitute successful 3D draws.

The pinned backend generated one static layout per linked program,
from GLSL sampler format only. 0036 derives the sampling type
from the actual bound WebGPU format and the enabled device feature
for R32/RG32/RGBA32Float, selects non-filtering only with a real
non-filtering sampler, and retains the Float/Filtering path for
ordinary filterable color. It does not turn on or advertise a
nonexistent feature or silently downgrade a filtering sampler.
Layout and pipeline cache are keyed by the flattened per-binding
signature; a signature change invalidates the current pipeline
so a linked program can switch between heterogeneous textures
without stale layouts.

### 0037: ordinary depth sampling is distinct from comparison

Actual race pass 3108, pipeline 418751, depth sample group 1
binding 3 (group 938333), sampler 938331 nearest, view 938332
depth-only `depth24plus`, on combined texture 811694 (768×432,
Depth24PlusStencil8, usage 23), expected Float/Filtering. Fragment
418740 genuinely samples depth from `ANGLE_texture_dtex`;
it is not a comparison sampler. Pass 3321, pipeline 813129,
and pass 3154, pipeline 418792, have the same class of ordinary
depth binding. A legal depth-only view inherits TextureBinding
from the underlying allocation; 0023 already selects this aspect
and depth-only view format. 0037 assigns UnfilterableFloat and
NonFiltering for ordinary depth sampling while retaining Depth
and Comparison for shadow samplers. Framebuffer attachments still
use their complete aspects. This does not by itself resolve
render-pass writable/sampled usage (see 0039).

### 0038: WGSL switch default, independent of bindings

Actual captured WGSL vertex shader 418754, length 7,794 bytes
(SHA-256 `fea894d9dcd29aae22435b4115f1d50abf88944cdd10dcafcfdbca1d12df2492`)
computes projected corner positions from a `gl_VertexID` switch
with cases 0–3, each breaking, and no default. WebGPU requires a
default; GLSL unmatched selection executes no body. 0038 emits
an empty default only if absent, leaving explicit defaults,
grouped labels and matching branches unchanged. No claim of
general nonempty case fallthrough translation, an existing
translator limitation.

### 0039: separately exposed depth write-access scope

Normal non-diagnostic `stk-0038/` uses the fresh 43beb6ff
managed publication and a clean 294-translation-unit ANGLE 0038
module (SHA-256
`ae75d765d3c0b80c70af007e871be2446a65c65d2021a7a5aae75206a2bac67b`).
It reaches the same original menu/race. The earlier float,
depth sample-type and WGSL switch errors are absent. At T+321.934
there is a new first independent Dawn error: Depth24PlusStencil8
usage TextureBinding|RenderAttachment includes writable usage
and another usage in one synchronization scope. The actual
`scene-10.png` still shows a black world and a HUD timer. This
run finishes the admission protocol, **not** the visual gate.

The baseline Inspector already records this condition: pass 3108,
3154 and 3321 have pipeline depthWriteEnabled false and stencil
write mask zero, but each attachment has depthReadOnly=false and
stencilReadOnly=false, Load/Store on both aspects. The sampled
depth-only view points to the same texture as the attachment.
The earlier sample layout validation masked this separate error.

0039 uses ANGLE's actual GL depth-write and effective stencil-write
state (the same predicates used by GL's read-only depth/stencil
feedback checks) to classify each aspect. A draw whose access
differs from the pending render pass closes the old pass before
creating the new one. Read-only aspects have undefined load/store
operations as WebGPU requires, and deferred clear values on
them are executed in a separate clear pass. The existing
deferred-clear helper's inverted has-value arguments are corrected
so this new path actually clears the requested aspects. Real
write passes, stencil tests and clear semantics stay intact; the
patch does not allow simultaneous writable depth sampling or
relax Dawn validation.

## Independently checked semantic regressions

Each focused case uses real GLES ES3 opcodes → ANGLE → actual Dawn
device/queue and exact framebuffer readback, not replacement WGSL:

- `sample-float32-nearest`: 0035 RED, 0036 GREEN; same linked
  program RGBA8 green → RGBA32F red → RGBA8 green, actual sampler
  object overriding texture linear settings, incomplete float
  linear fallback black/opaque, ordinary linear RGBA8 interpolation
  purple (128,0,128,255). Later expanded to actual vertex texelFetch
  on RGBA32F/RG32F, exact red and (64,191,0,255).
- `sample-depth-stencil-nearest`: 0035 and 0036 RED, 0037 GREEN:
  ordinary sampled depth 0.25 yields (64,0,0,255); original
  comparison sample remains (255,0,0,255).
- `wgsl-switch-without-default`: 0035 and 0037 RED, 0038 GREEN:
  fragment matching/grouped and unmatched selectors, nested
  missing-default with explicit outer default, actual vertex-ID
  switch all exact expected pixels.
- `sample-readonly-attached-depth`: 0038 RED with the newly
  exposed usage-scope error; 0039 GREEN: sample read-only depth
  0.25, write real depth 0.5 and stencil 7, then sample the updated
  depth with stencil EQUAL and KEEP, exact red64/green/red128.
  Existing `clear-depth-stencil` remains GREEN.

The red/green logs, intermediate module hashes, and separate clean
build logs are in the evidence root. The 0039 clean build
from pinned ANGLE revision `3a08fe158c95b95504fc913b3f499951adf1f92a`
uses all 294 translation units with the full 0001–0039 patch
chain, and matches the two-unit 0039 draft module bit for bit.
Fresh managed publication is built from the 43beb6ff source
archive, using the pinned native archive from Round 8 (unchanged
Core source/CPU configuration, not old managed output).

| Component | SHA-256 |
|---|---|
| ANGLE 0039 Wasm (intermediate) | `245d8f380cfddf44fcfb8d6fa7995badffa00651fe526ce1bb357e5d97d4bfa0` |
| ANGLE JS module | `729c9b44580c8b104817c76d67d37fd5425a5a00d94e101c232e21261c74ca90` |
| GLES command table | `25d4cf6e52ffe73ccb672bd24ba55f77b09780fe58591cd3f2953aba08bea2cd` |
| dotnet.native Wasm | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Fiberish.Core Wasm | `584de8fdd1c2f2910590e16c016a12a3cc2506b129d1113ca9b8a6b89f485055` |
| index.html | `179e81eb2b0a75ff15841742bb5fb871daf6035537eda1be8900162a23922f99` |

## Remaining content fault after 0039: logical UBO extent vs WGSL padding

The normal `stk-0039/` run (no Inspector or diagnostic runtime)
reaches the same race. One Singleplayer touch only highlights the
tile; the app leader remains in epoll and there is no input ANR.
After 123 host seconds of observation without repeated input, a
newly reviewed unchanged target is tapped once and the kart
selection opens. The subsequent normal path enters the race.
The exact default race world remains black even though **none
of the four earlier Dawn errors**, invalid render command
buffers or app ANR are observed. The actual Pause/resume/Pause/
Exit Race sequence returns to the main menu. This demonstrates
that validation fixes alone do not establish visual compatibility.

A **separate actual 0039 Inspector capture** (`stk-0039-capture/`,
294,378,760 bytes, SHA-256
`30605dada8c3294275b6529dee938bd6bf42ba64d793f8b6f75dbf41872b011a`)
is armed on the actual black race controls. It contains one actual
present, 1,629 commands, 67 render passes and 31 actual draws.
Thirty-four real full-size payload images were decoded offline.
The 768×432 G-buffer color targets 799648 and 799650 and the
subsequent 799507/800779/800781 targets are uniformly zero RGBA
across captured payloads; the real composed 960×540 target
contains the HUD. This is not a display compositor color issue.

The geometry pass at ordinal 7 configures pipeline 402115,
four vertex/instance streams (including actual VBOs),
16-bit EBO, group 0, group 1, group 2, then ends without a
draw. The same pattern repeats in passes 26, 50 and many other
MRT geometry passes. Group 3 layout 402106 demands minBindingSize
592 for its uniform block. The original APK shader header contains
a std140 block with nine mat4 values and a final vec2 (584
member bytes), and the captured device resource history shows
25 genuine uniform-capable 584-byte allocations, not a 592-byte
allocation. The capture does not itself identify the GLES bound
buffer ID at the rejected draw; it establishes the absent group 3
and the matching size disparity. The backend's own logical
range guard stops before the draw, so Dawn does not receive
an invalid command. This hypothesis is tested independently:

`uniform-block-tail-padding` uses the same GLSL layout and a
literal 584-byte GLES buffer, exact shader data. On 0039 the
reflected size is 592, GL_DRAW_ERROR=1282 (INVALID_OPERATION),
pixel (0,0,0,0), zero WebGPU validation errors. Thus the earlier
missing-draw/G-buffer pattern is independently RED without a
Dawn validation fault. The same probe on 0040 reflects **584**,
GL_DRAW_ERROR=0, exact (64,128,191,255), and an aligned nonzero
offset range of length 584 produces (255,64,128,255). A 580-byte
range lacking an actual member is still rejected with
INVALID_OPERATION and cannot alter the framebuffer. The old
32-byte UBO probe also passes.

0040 separates GLSL std140 member extent from physical WGSL
trailing struct padding. GLES reflection and the existing logical
bounds check use ANGLE's std140 encoder's actual member
extent; the backend allocates 16-byte-aligned physical storage
for uniform-capable buffers while retaining the exact requested
logical GLES size. The WebGPU layout and binding extent use the
padded size, with a separate checked physical extent test (offset
and length must fit allocated backing). Extra terminal padding
is not a shader-accessible member; the patch does not allow
undersized logical member ranges, read past physical backing,
alter shader values or suppress validation. This also preserves
normal indexed range/offset and buffer replacement semantics.

## 0040 normal-runtime default race: visual and driving PASS

The final 0040 module is a **fresh clean 294-translation-unit build**
from the pinned ANGLE source archive with 0001–0040 applied in order;
its Wasm and JS/table bytes match the three-unit incremental build.
The patch sequence in the actual build script was also reverse-
checked/reapplied on a separate final source copy, and that source
tree is identical to the clean compiled source (`patch-reapply-0040.*`).

Final fresh published runtime at `final-publish/wwwroot/`:

| Component | SHA-256 |
|---|---|
| ANGLE 0040 Wasm | `d9fe9b3974a9049c255b2452dcd01ce1568ee7b4055155917cd3244181724eb4` |
| ANGLE JS module | `729c9b44580c8b104817c76d67d37fd5425a5a00d94e101c232e21261c74ca90` |
| GLES export table | `25d4cf6e52ffe73ccb672bd24ba55f77b09780fe58591cd3f2953aba08bea2cd` |
| dotnet.native Wasm | `591f34fe5e68526c798a3a1551aed0615a7afe2b62c4334a7116cce24884f33e` |
| Fiberish.Core Wasm | `584de8fdd1c2f2910590e16c016a12a3cc2506b129d1113ca9b8a6b89f485055` |
| index.html | `179e81eb2b0a75ff15841742bb5fb871daf6035537eda1be8900162a23922f99` |

`stk-0040/` uses the original signed APK, the same fixed image,
fresh 960×540 guest, original graphics settings and **no
Inspector/diagnostic bridge**. BOOT_READY T+161.578, INSTALL_RC0
T+219.868, START_RC0 T+225.005. Actual Apply → decline optional
network and tutorial → Singleplayer → Tux → Novice Normal Race →
Oliver's Math Class → Start Race (6 laps, 3 AI). The 3D preview
model is now visibly rendered, as are the actual start-grid
opponents, textured classroom, track and red player kart. The
start light, timer, rank/delta, lap indicator and mini-map are
visible. Contrast with the black-world 0035/0038/0039 screenshots.

The external reviewed scene runner extends only the operator
review window and allows bounded real pointer holds (maximum
10,000 ms) in addition to the original guarded taps; it does
not modify the production runtime, image or APK. Each hold has
a fresh screenshot approval, the same unchanged 8×8 target
check, and actual Playwright canvas pointer down/up with the
requested delay. No blind input playback. Eight actual 10-second
holds before Pause, including straight acceleration, right and
left steering/acceleration, and reverse/steer correction.
The environment, vehicle heading/distance and mini-map player
marker change substantially; collision stars are visible.
The in-game timer advances 2.833 → 80.333 s (77.500 s),
with 80 s of deliberately held host input over a 196.829 s
reviewed host observation interval. There are operator review
gaps between holds, not a claim of uninterrupted pointer
pressure. Lap indicator advances from initial race entry to
1/6, and the mini-map position progresses; a complete lap
was not achieved by this bounded manual drive.

| Actual screenshot | Host T+ (s) | SHA-256 | Reviewed state |
|---|---:|---|---|
| scene-06.png | 318.170 | `e6c318194f14f5d6424dd34084206135776cda484c114b27cddb2cf88a581524` | Tux red kart fully visible |
| scene-11.png | 381.563 | `827ae09e45b7476e30c7657db79aa60d069c2dee091f36788d4f4d3eef95743e` | start grid, environment, opponent karts |
| scene-12.png | 397.749 | `84ad4b49bce4e86ddc6062a996d38e62215af8fd95d8cc157ac2e5f52dfca9b6` | race timer 2.833, start pose |
| scene-13.png | 424.095 | `c70ac11cfd9d6476fcf2c742f172b44963048a31540b2df0df0e6558bc9dbbda` | 13.333, driven near book wall, lap 1/6 |
| scene-14.png | 448.455 | `5dee78d1e9260b028a4ee223ee19174e525d12ce509eb4d1e2f1fadfdb0fc6b0` | 22.433, real right turn, different block row |
| scene-15.png | 472.812 | `a9bc22230d1a1d0cddf24315f68a888e134915e32d4af5f455aad69ba3d00a40` | 33.283, near notebook wall |
| scene-16.png | 495.189 | `a81a7d2a1703ae6afeff90fd5fbea8c26b4e9f84f71f258d364ccc0f323e5673` | 42.483, different course segment, large Tux block |
| scene-17.png | 517.511 | `60d13e90a0d48ff4503c0cc8eca3bcd387715f56716644117bd0e9de7ebf52d7` | 51.583, actual collision stars |
| scene-18.png | 541.854 | `3b61680c3749eb9d241448e1ad6768ba31a57e9e98856c00592bf6f0475ef093` | 61.133, reverse/steer correction |
| scene-19.png | 566.187 | `f37386262e611a325644bd9ba9cb13081752ee3dc1c959305b45db612594e5af` | 69.833, open classroom track segment |
| scene-20.png | 594.578 | `6499ed2f1754a537eea0662e2f5b6db4891622283af5776fd337d191670ebf8c` | 80.333, pencil/book fence and changed mini-map marker |
| scene-22.png | 635.313 | `bf4cd5b91a18e67381f097469715b597acf6d1ebf0e101a5cd3cab38687d0b56` | Paused over actual 3D scene |
| scene-23.png | 649.645 | `7c544a1174d15200a5e014310649d7a95cb50723b47954ac08f03dee54bde00a` | Back to Race, 97.483 |
| scene-24.png | 674.044 | `90ebff9f8c597c130532a45d74acbb85da9ca4a1b4b117c7421ccb7793886c98` | 107.833, actual post-resume movement |
| scene-25.png | 688.378 | `67a09b3321a8dc06357caeb811000d65e23a49e89a2ea0bf974566684117c22f` | second pause |
| scene-26.png | 700.669 | `72f8694786877da5a2d065bb27fdf313600d28766539584b59407b337aa5d5c8` | normal main menu after Exit Race |

A pause attempt targeting the transparent gap between the
orange bars is correctly rejected by the original target-region
comparison; no touch is sent. A newly reviewed opaque bar
target is used once, opening the actual pause menu. The normal
Back to Race action restores the rendered scene. A ninth
10-second real steering/acceleration hold changes the visible
pose and surroundings again, followed by actual Pause/Exit Race
and the main menu. 12 real taps and 9 real holds, 1 changed
target rejection. The original admission protocol exits 0,
ADMISSION_ONLY and operator_finished=true; the separate
`operator-accepted-result.json` records the actual visual/driving
gate and SHA/timeline evidence. No matching Dawn/WebGPU
validation errors, invalid command buffers, ANR or app crash
are observed through the end. No physical per-app FPS is
claimed; the in-game timer and host hold durations are not
physical presentation measurements. Native pixel-for-pixel
parity and full-lap/race completion are not certified.

## Android HOME visual limitation (pre-existing)

The HOME transition is not equivalent to a fully rendered Android
desktop. The actual Round9 P03 background screenshot shows a black
desktop with the search/navigation elements still visible. The same
appearance is present in both independently retained 0035 Round7 and
I03+0035 Round8 screenshots, reviewed side by side rather than inferred
from lifecycle markers:

| Evidence (original PNG) | SHA-256 |
|---|---|
| `/private/tmp/podish-browser-round7.GsPqQK/joint-0035/p03/background.png` | `ca225a9e0f8f1c4cb0cf41df57f46202d9db33ecc4538118218a2121621f7a50` |
| `/private/tmp/podish-browser-round8-input.9yl3Ub/p03-fixed-retry/background.png` | `dfc246c124c40a374985aaa4f2fe045c31c0a5dca7d4e539a1d88332976af7f9` |
| `p03/background.png` | `d9b0116c01723dee65f5c663b21ef9fc640212bd5aeb6832625348e8ddb4cd29` |

The Round9 log confirms QuickstepLauncher as the resumed activity at
T+258.086; at T+256.355 SurfaceFlinger reports
`captureScreenCommon: Buffer failed to allocate: 5`. Similar capture
errors are also seen in both earlier rounds and Launcher pause timeout
is seen during startup in Round8/Round9. These observations do not prove
the cause of the black desktop; they establish that it predates 0036–0040
and that HOME is not merely a still-running foreground game frame.
No desktop wallpaper/icon rendering acceptance is claimed. Launcher/
SurfaceFlinger diagnosis and correction is a separate task from this
ANGLE STK race repair; no change was made to Android HOME or the image.

## Final serial regression gates (same fresh publish, 0040)

### Chrome/WebGPU and host suites

All eleven Chrome suites exited 0 in `probes-final/` using the
final module above: NPOT 2/2, eight-level mip 8/8, Godot ES3 27/27,
triangle fan 4/4, facing 3/3, WGSL 11/11, legacy luminance 2/2,
sampler array 5/5, vertex attributes 7/7, synthetic Inspector capture
and replay, and the five new focused STK semantic probes 5/5.
All logs and individual exit statuses are retained. The synthetic
Inspector probe is separate from the actual STK captures.

Fresh final host tests (`final-unit-0040/`): .NET 6,098 passed,
one existing skip (individual passing counts 14, 2669, 3277, 32,
53, 53); Browser ES3 graphics bridge 19 wire checks; Python 228/228
(including 28 LTP tests), Node frontend 9/9, browser touch queue and
Swift contract checks all passed. Python was run with
`platform.platform()` preinitialized before unittest discovery,
avoiding the pre-existing subprocess-mocking interaction; the earlier
failure output remains in `final-unit/`. No native standalone CTest
run is claimed.

### P03 — strict original runner, pass on serial retry

The original runner and independent Round8 evidence checker were not
changed or relaxed. First run `p03/` exit 1, independent audit exit
1: all producer counts and HOME/HOT passed, but phase1 barcode
failed (2/3 screenshots passed). The actual rectangle is drawn at
y=184 while the initial logged TOUCH_TARGET is y=206, the same
22-pixel layout displacement previously seen. The initial report,
PNG, logs and audit remain unchanged. An interrupted intermediate
retry `p03-retry/` was incomplete and is not counted as a pass.

The fresh serial `p03-retry2/` run exited 0 with
`PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`; independent audit
exited 0 with `PASS_EVIDENCE_GATES`, zero errors, verified final
module SHA. Producer phases 60+1+60 consecutive and strictly
monotonic; actual canvas touch (no guest-control fallback), HOME
and hot re-entry. All three 960×540 color and barcode gates passed
at [351,184,257,193]; reviewed screenshots:

| Capture | Host T+ (s) | SHA-256 | RGB and barcode |
|---|---:|---|---|
| phase1.png | 208.464 | `1b6c2b46da97db11b6ab77100d004b6dd70d9c354cd5eab5f29f25ef5eca537d` | (255,220,180), 001111 |
| touch.png | 228.653 | `7fc2a8367464646649360a4b4d3179ea6fa7e545c4decdb3dba37d14e0b84d4a` | (89,100,194), 100000 |
| background.png | 252.794 | `ed1bd218a4bc0bfc4d241aab9d0fa9410875926acf48a6c107aa2928ad22a045` | actual HOME, pre-existing visual limitation above |
| phase3.png | 274.929 | `ce4b0d24b15a5f01aa982497a92ee9e7dff8f31ee3ba739060abb3fa5e01ed94` | (21,38,30), 001111 |

Surface history shows 60/61/60 desired, actual-present and ready
rows. Whole-display submitted/completed 409/409 does not establish
continuous distinct app presentation or physical app FPS.

### Godot — actual active → game-over → retry

`godot/`, final normal runtime (no Inspector), existing verified
local GLES squash APK; exit 0. Guest renderer marker
`PODISH_GAME_RENDERER rd=false api=OpenGL ES 3.0 ... device=ANGLE
(WebGPU, WebGPU, )`. Independently reviewed the actual player,
enemies, orange pillars, score, and white arena, followed by the
gray game-over overlay and clearly legible white “Press Space or
Enter to retry” text. At three independent floor sample positions
(200,180), (300,400), (700,320), RGB is exactly (255,255,255) →
(141,141,141) → (255,255,255). Actual focus-guarded guest-shell
KEYCODE_ENTER at T+256.444, RC=0 at T+257.016, and new central
player/white arena at T+257.597. No diagnostic capture trigger,
no matching Dawn validation/ANR/fatal event; admission-only runner
status is retained, not a full game-performance claim.

| Reviewed PNG | Host T+ (s) | SHA-256 |
|---|---:|---|
| early-08.png | 223.697 | `35c40ad721d3767c40119efd476a159836c4f21d91b6ddf780dd648a420c4902` |
| early-11.png | 230.066 | `e387e77824e0b64f5f6555b6687d743affb1a77263809f5beb8ce7f511747000` |
| early-24.png | 257.597 | `4754c714fd9404923d15a94d37a8cd34037101437dc7cd883738f76fc230f83b` |

`early-captures.json`, `capture-trigger-evidence.json`,
`retry-visual-candidate.json`, console and input markers are
retained. The retry uses real focused key injection, not a touch
or page reload.

### Luanti — actual menu visual and settings interaction

`luanti/`, original signed Luanti 5.18.1 APK, final normal runtime,
runner exit 0. Reviewed full Luanti logo, readable tabs, descriptive
text, Install a game button and gear icon above moving sky/clouds.
Real canvas gear tap at (765,113) T+276.941 with unchanged target
comparison opens the settings screen; readable Accessibility,
Controls, Graphics and Audio sections, language, font and scaling
controls, checkboxes and scrollbars. Reviewed and ended normally.
No matching validation/ANR/fatal events. This is the required
menu/settings regression, not an installed-world gameplay claim.

* `scene-00.png`: `c6406d523c53ca185624226b14e6ed69e1d680286e8e3818239b063bd92389b9`
* `scene-01.png`: `01271af66292455c66ff4527a2ef7429f0f7dd170a737d1391ad9132283ac4a8`
* `scene-actions.json`: real_canvas_touch_sent and operator_finished.

### Shattered Pixel Dungeon — short real HOME/HOT input regression

`spd/`, original signed v3.3.8 APK, final normal runtime, original
Q03 runner with short 1-second warmup/sample, one repeat, scheduled
HOME after heartbeat 30, 30 guest seconds at HOME. Runner exit 0,
ADMISSION_ONLY and operator_finished=true. Real UI selects Warrior,
starts the dungeon, Continue, and enters first-floor gameplay. One
initial 8×8 target change is properly rejected, then two successful
real tile movements (right, up) before HOME. Actual HOME command RC0
T+410.333, HOME focus T+415.059, hold end T+446.789, re-entry RC0
T+452.860, app focus T+458.258 and scheduled complete T+466.484.
Pause/stop/new resume callbacks and foreground→HOME→foreground
are all independently evidenced in summary. HOME again has the
known black desktop, not a game freeze. Same game scene/position
returns. Three actual post-HOT tile movements up, up, left at
T+501.197, 513.464, 525.714; the stairs shift by 32 px as expected,
the new corridor, book and bridge become visible. Observed a further
122.635 host seconds after the last move, still undimmed in app
with no matching ANR, input dispatch timeout, fatal or Dawn
validation error. The short Q03 presentation sample itself is
UNAVAILABLE (actual-present history not strictly increasing, zero
measured windows); no app/performance claim is derived from it.

| Reviewed PNG | Host T+ (s) | SHA-256 |
|---|---:|---|
| scene-02.png | 282.901 | `fe40214f39bb07a6fcd00d7e162b98f5dd606bc8ac779f63e6e6e253a8c5e046` |
| scene-05.png | 317.815 | `a7ebf47be09c9fd52af23bc665e5f569a56cb85b424c69dc06bdb3b188aa21c2` |
| scene-06.png | 336.077 | `bf96832043141d6716024ed1717fdb3787576e7121b349bf91bff1e0317086dc` |
| scene-07.png | 348.327 | `8171bca6d524ad124425c9916fbb71da6e21c70b489b5f4773611e917a1b2e88` |
| q03-scheduled-home.png | 416.673 | `c96fd9021b3fe8ec582513b2d118d280559267d450eef060d9f93f3e0c2c7a62` |
| scene-08.png | 487.040 | `b34dfc0f2895fa1b057c4cb1c241a154047c88889ce0e2f1a917dde9d6c42877` |
| scene-09.png | 505.306 | `b7293c357101f2e64267d0b984dfc1d6dce6e0a3c6dba81221731fa5f524b3b5` |
| scene-10.png | 517.572 | `a41177376333dabb80878b7025a175c5696bcbad8ba9dbad66cb3a7e34e6e674` |
| scene-11.png | 529.823 | `de6bc9f628bb6bd788ffdfa0cd3dc401a5475db4593b4567b1eb672530ccb33c` |
| scene-12.png | 648.349 | `98eb1feafbbf194cae09cfe7987fada0fe49e0df4052dcb64a07ee4f7706dcaa` |

All nine actual canvas taps, one target rejection, scheduled
transition without canvas touch, and last refresh without input
are preserved in the original runner's scene-actions.json.

## Completion and hygiene

* The requested actual STK visual/real input race gate is satisfied,
  as are all eleven WebGPU regression suites, strict P03 serial retry,
  Godot active/game-over/Enter retry, Luanti logo/text/settings, and
  short SPD HOME/HOT real movement regression.
* Not certified: native STK pixel equivalence, entire lap/race
  completion, physical app FPS or continuous distinct presented frames,
  Android HOME desktop visual completeness. P03 first failure and
  interrupted retry remain preserved, not overwritten.
* Original baseline archive/module, STK/SPD signed APKs and pinned
  image manifest rechecked using Round8 inputs.sha256 (all OK,
  `input-final-verify.log`); image layer sizes and SHA checked in
  `image-layer-verify.log`. No APK/assets or fixed input edits.
* `git diff --cached --check` clean; external guest-facing hygiene scan
  `final-host-info.log` reports CLEAN_NO_HOST_INFO. No build artifacts
  committed. All Round9 test Chrome/guest/runner processes ended before
  handoff. No unrelated process was terminated.
