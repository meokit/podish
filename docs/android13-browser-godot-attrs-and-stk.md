# Browser GLES3 vertex attributes and STK 1.5

## Scope and frozen inputs

This track starts from `ec74c08d` on the Browser ANGLE WebGPU path.
The Android image, signed APKs, native GPU path, emulator CPU and
guest game runners are unchanged. The tested Browser publication was
built from a fresh archive of that commit with the .NET 12 SDK
and native Wasm archives rebuilt (the CPU source differs from the
earlier 7b029b15 publication). The ANGLE source is pinned at
`3a08fe158c95b95504fc913b3f499951adf1f92a`. All builds and game trials
use a new external scratch directory; previous trial directories
are read-only references.

The Stage 2 Round-2 NFC Browser image was checked against its OCI
manifest and all three layer digests. The rootfs layer is byte-identical
to the specified NFC-received browser-rootfs archive.

| Input | SHA-256 |
| --- | --- |
| Godot Squash GLES3 APK | `fa00fa5e04c50503ef5003c8e1cbd39ebbb50bc1416d600ffdc9bc3832fb84f8` |
| SuperTuxKart 1.5 APK | `e1f2f49152abfb8f3ed0ced47981e84096758bff9758563aa3b917111a2a3cbd` |
| Unciv signed APK | `f02e11184b4a0e2b22d963c687a6e189e83dc6310fcb7b6660c09d93b5516209` |
| Shattered Pixel Dungeon 3.3.8 APK | `f4d0323def2790a6709cea2405b0f492ccb23a853232846bbd70b339ac56bcf9` |
| Browser OCI image JSON | `c50eafcdb276bde91d7f933a9757f7a0638514cb95ed95845298aa0c98591d36` |
| Browser rootfs | `f62004a8a702f6abc2f131be1c729ecc80c9bc335af7f6df269f1eddd039d464` |
| Graphics adapter layer | `80ff9bbbabda7b73d7f2762451b220834ee9a54fc24a552f960bc0b8cb421734` |
| Lifecycle adapter layer | `1857e2c74e5b293a76e7fc8e611865f479bb1fb9ffac5c74c594fa83cdf9a5be` |

The prior evidence's directory named `wgsl/final-module` actually
contains the earlier Wasm with SHA-256
`df2da8a3ce5293c6d2cb7c1e8ebc6fe1886d8552651349e2aeead2c80f27e190`.
It matches that directory's original digest manifest, not the final
0028 build cited in the [previous report](android13-browser-godot-gles3.md).
The sibling `wgsl/final-stage2` and prior canonical final runtime
contain the identical documented 0028 Wasm
`b11fe1d8c43838911c7b0a16acfc37513828e85c1d9d7528d8e859a59dfdb768`.
Both sets of frozen artifacts are checked, with the initial mismatch
retained in the evidence. The tests identified as 0028 use the latter.

## Stage 1: STK on verified 0028

Using the unmodified `run-browser-scene.py --cts-immersive-confirmed`,
the fresh runtime with the verified 0028 module reached
`ADMISSION_ONLY`, runner exit 0. The first actual 540 x 320 Canvas had
a recognizable checkerboard flag loading screen, clock, Loading text
and orange tip. No game input was sent; after a further three minutes
the final Canvas was captured through the exact hash-bound finish
mechanism. Both images were opened and visually inspected.

The final capture shows the actual STK main menu (STK logo,
Player, Story Mode, Multiplayer, Addons and bottom icons) behind STK's
own modal warning: the screen resolution is too low to run STK.
The green OK control is visible. This is **menu rendering with an
in-game resolution warning**, not a black screen, not an Android
immersive system dialog, and not a playable/racing acceptance result.
The runner's status remains `CAPTURES_PENDING_QA` /
`compatibility_pass=false`. No FPS or time-trial result is claimed.

| Capture | SHA-256 |
| --- | --- |
| scene-00 (loading) | `ea5730f5adb5bf1d6c6da8628060251d5bb0c7e84ce2db9b30023bbb910a626f` |
| end-admission (menu with resolution warning) | `7bb8233e1e8dcff59b2d99fe40679a6b76788bd7d5d7ed3206ff2bbfec52cbd8` |

The actual console contains zero WGSL parse errors, zero unnamed
interface-block error mentions, zero unavailable GLES opcodes
(including 120/125/270), zero attribute location errors, zero missing
vertex slots, zero invalid pipeline/command-buffer and zero WebGPU
validation records. There is no related app fatal, worker failure or
SIGILL. There is no measured high-location compiler failure in this
STK trial; unlike Godot, there is no evidence of an attribute-limit
blocker to diagnose in this run.

## Actual Godot baseline and RED

A diagnostic-only Browser copy records raw GLES shader submissions and
vertex-array state before ANGLE validation (buffer object, VAO, location,
type, stride, offset, divisor, enabled state, draw). The diagnostic uses
the earlier canonical Browser publication with the same 0028 module
and unchanged Browser source, separate from the fresh production trial.
It records 29 high-location shader submissions in the Godot context,
including six Canvas variants, 40 pointer declarations, 29 distinct draw
requests and 60 disables at locations 8–11. No high vertex pointer or
high-location draw was submitted in the measured baseline: the Canvas
shader compiler fails before these bindings can occur. The existing
mesh layout uses locations 0/1/4, including the same VBO at different
strides (12 and 8) and offsets (0 and 1524), with a separate UV VBO.
Canvas shader declarations include 8–12 as vec4, 13 as vec4/uvec4
depending on the variant, 14–15 as uvec4. The diagnostic produced no
failed trace POSTs. Its actual final image was reviewed as PARTIAL_SCENE
(brown-dark arena and four red pillars, missing character, Score/HUD and
retry), not a complete entry screen. The console has eight attribute
location errors in this trial (one specialization; the earlier report
measured 16 in two specializations). No old WGSL or WebGPU validation
errors recurred.

The independent Chrome WebGPU probe reports Apple Metal limits of
16 vertex attributes and 8 vertex buffers, but GLES caps of only
8 attributes on 0028. Five distinct cases fail shader compilation
on the real module with attribute-location errors (0/5 RED);
there is no synthetic cap override.

## Patch 0029: dense physical slots, original shader locations

The old 0027 sparse-slot correction matched shader locations to physical
buffer slots. It could not express the actual GLES minimum number of
attributes without exceeding WebGPU's smaller slot count.

The new `VertexArrayWgpu` resolves live VAO bindings against the
current executable's active locations at draw time. Original shader
locations are preserved: enabled arrays unused by the executable
do not allocate slots, and compatible inputs with the same BufferHelper,
array stride and divisor/step rate share compact physical slots.
Each base is four-byte aligned; per-attribute offsets are relative
to the base and fit the layout stride and WebGPU format alignment.
The pipeline descriptor's key encodes packed slot, relative offset,
format, stride and step mode. Actual GPU buffer identity and base offset
are bound separately using the current VAO, including after reallocation,
program switches and VAO switches. It is no longer necessary to reserve
null buffer layouts for unused high locations.

When layouts cannot be represented directly (client arrays, converted
formats, non-unit divisors, or too many independent VBO sources),
the implementation streams/interleaves the affected attributes into
vertex-rate and instance-rate staging buffers. If direct and staging
layouts would exceed the device cap, the direct sources are also
interleaved. Non-unit divisors expand into per-instance values;
vertex range handling retains original indices, including nonzero
first vertex and indexed draws. Disabled active inputs use a separate
zero-stride constant stream containing GLES current values with the
shader's numeric type. Ordinary direct layouts avoid CPU readback;
fallbacks requiring GPU readback may be expensive. Unrepresentable
sizes/offsets are rejected rather than submitting invalid WebGPU
commands. This does not claim universal GLES conformance for other
unsupported backend features.

The device attribute capability, bounded by ANGLE's supported
location count, now provides `GL_MAX_VERTEX_ATTRIBS` (16 on the
tested device). Buffer consumption remains capped by the actual
WebGPU buffer limit (8), including the staging fallback.
The packed vertex format field accommodates the full format enum
rather than truncating it to five bits. Existing Browser client-array
cap handling already reads the GLES capability from ANGLE; the
206-entry command table and Browser transport are unchanged.

The build script includes 0029 and supports repeat builds after its
replacement of earlier 0010/0017/0027 hunks. The full ordered patch
chain has been applied independently from the pinned source, and
all 41 files changed by that chain are byte-identical to the compiled
source. The standard isolated Emscripten 5.0.6 / Emdawn build exits 0.

| 0029 intermediate module artifact | SHA-256 |
| --- | --- |
| angle-webgpu.wasm | `b3f996ab83a3c365ee74fa0d411f335d6d1aebe20e134c0e76dc97300238a9b3` |
| angle-webgpu.mjs | `729c9b44580c8b104817c76d67d37fd5425a5a00d94e101c232e21261c74ca90` |
| gles-commands.mjs | `25d4cf6e52ffe73ccb672bd24ba55f77b09780fe58591cd3f2953aba08bea2cd` |

The synthetic probe is reproducible on either module:

```sh
python3 tests/gles/run-webgpu-vertex-attrs.py --module "$module" --chrome "$chrome"
```

| Probe | Actual WebGPU physical layouts on 0029 | Result |
| --- | --- | --- |
| Sparse locations 0/9/15, one unused enabled location | 2 slots | PASS |
| 16 interleaved locations, BufferData, BufferSubData, VBO and VAO changes | 1 or 2 slots according to binding | PASS |
| 16 locations in one VBO with distinct vertex/instance regions | 2 slots | PASS |
| 16 independent VBOs, typed attributes, nonzero first/index offset, divisor 2 | 2 interleaved slots | PASS |
| High enabled/disabled inputs and typed current values | 2 slots, one zero-stride | PASS |

All five are GREEN on 0029, with 21 exact RGBA samples,
zero GLES errors and zero WebGPU validation errors. The probe inspects
the actual Dawn pipeline descriptors and shader locations, not only
the compile result or a cap value.

## Measured Canvas slot packing and second shader-stage repair

The 0029 diagnostic uses the fresh ec74 publication. In the actual
Godot context, VAO 8 and program 145 use rotating instance VBOs
11, 14 and 17. The new high-location declarations are not independent
sources:

| GLES locations | Input format | Stride | Relative offsets | Divisor |
| --- | --- | ---: | --- | ---: |
| 8–13 | float32x4 | 128 | 0, 16, 32, 48, 64, 80 | 1 |
| 14–15 | uint32x4 | 128 | 96, 112 | 1 |

The eight attributes share one instance-rate WebGPU slot in the
observed Canvas pipeline and the actual GPU draw binds that slot.
The diagnostic recorded 120 raw pointer declarations (80 high),
nine distinct high-location draw requests, 17 distinct bound high
GPU draws across Godot and system contexts, and nine high-location
pipeline IDs with at most two physical slots. No missing slot or
attribute-location error and no trace POST failure occurred.
This directly verifies the physical packing, not just the new cap.

Both the diagnostic and uninstrumented 0029 real Godot captures,
however, still show a dark arena and four pillars with bluish tips,
not complete rendering. The trace's exact final Canvas hash is
`05a78a65f5dd8a1f7146b54c26d08f6db87ea41a40e14171d62e7f682f4610f3`;
the uninstrumented 0029 trial is
`595681c250d509d86bb8a4244ec22cf1277138dea8f7b98218adc45b190f905c`.
The latter independently reports 22 WGSL errors, 3344 invalid
pipelines and 3344 invalid command buffers, 0 attribute-location
errors, 0 unavailable opcodes and 0 missing vertex slots.
Once the previous compiler gate was removed, 24 WGSL parse error
records appeared: three distinct unresolved boolean-vector mix
operators and nine distinct integral varying interpolation errors
(each repeated twice). Secondary invalid pipeline/command buffer
records occur. These are not vertex-buffer validation failures.
All six newly captured Canvas GLSL pairs link at the GLES
interface, but 0/12 emitted WGSL modules compile on 0029.

Patch **0030** repairs both newly exposed shader translations:
GLSL boolean-mask mix uses WGSL select with the original argument
evaluation/order, while numeric mix is unchanged. Explicit flat
vertex-output and fragment-input varyings (including integer
and floating-point values) emit `@interpolate(flat)`, without
adding the annotation to vertex attributes or fragment outputs.
The link-time location markers remain valid. This uses WebGPU's
provoking-vertex convention, not a general emulation of GLES's
last-vertex flat interpolation for primitives whose flat values
differ between vertices. Godot's per-instance fields are constant
over these primitives.

Two additional standalone cases first reproduce the failures on
0029 (0/2 RED); the 0030 module passes the complete 7/7 probe
with 25 exact pixels and zero validation errors. The same six
captured Canvas pairs link 6/6, with all 12/12 emitted WGSL modules
accepted by Dawn. The complete 0001–0030 patch chain applies
independently and the 41 changed source files match the built
checkout.

| 0030 module artifact | SHA-256 |
| --- | --- |
| angle-webgpu.wasm | `8a0dd8a0eb50031ea6b4ea91adcaaf420074f5c267bf48c4bffad57fdfa2d811` |
| angle-webgpu.mjs | `729c9b44580c8b104817c76d67d37fd5425a5a00d94e101c232e21261c74ca90` |
| gles-commands.mjs | `25d4cf6e52ffe73ccb672bd24ba55f77b09780fe58591cd3f2953aba08bea2cd` |

## Regression gates on 0030

The existing regression shaders and probes are unmodified. The earlier actual
Godot capture replays 35/35 GLES program links and 70/70 emitted
WGSL modules accepted by Dawn, with no scope errors. This is a replay
of the previous captured shaders, not a substitute for a real high
location Canvas draw.

| Standalone Chrome gate | Result |
| --- | --- |
| Godot WGSL | 8/8, 19 exact pixel checkpoints |
| Godot ES3 transport | 11/11, zero validation errors |
| Unciv sampler array | 5/5, 10 exact pixels |
| AArch64 guest wire integration | 3/3 checkpoint groups, exact RGBA (64,128,191,255) |

The guest wire integration uses the actual generated thunks,
the fresh .NET Browser runtime and ANGLE. It verifies high guest
pointers, reflection and ranges, shader count, 64-bit queries and
sync behavior. Its actual blue 540 x 320 Canvas and the standalone
ES3 blue swatch were opened and reviewed.

The eleven existing Browser GPU/GLES gates also exit zero on the
fresh publication and exact final Wasm:

| Gate | Exit |
| --- | ---: |
| Generated GLES3 window, four asynchronous frames | 0 |
| GLES2 client arrays, sparse EBO, pack alignment and readback | 0 |
| GLES3 pack row length/skip, finish fence and draw | 0 |
| GLES3 signed/unsigned scalar/vector shifts | 0 |
| Batched interleaved CLEAR/SRC rectangles | 0 |
| Deferred EBO survives nonindexed draw | 0 |
| GLES2/GLES3 glyph-alpha bands | 0 |
| Legacy buffer map, partial write/flush/12 MiB upload | 0 |
| Generated buffer map and draw | 0 |
| Standalone offscreen host GLES2/GLES3 probe | 0 |
| WebGPU Inspector nested worker draw/submit | 0 |

No matching unavailable-opcode, shader or validation error markers
occurred. One initial readback-client invocation failed during
Browser worker bootstrap and hit its original timeout, before the
probe could execute. Its log is retained. A fresh retry on the
unchanged 0030 runtime passes the original pixel and guest exit
assertions; no probe assertion or timeout was changed. The ten probe Canvas captures were opened and visually
checked (the mapping-only fixture is intentionally black).
The actual colored triangles, bands, rectangles and swatches match
the expected content; comparison with the prior captures shows
identical render content, with differences only in the bottom
status/overlay strip where present. Inspector has 27 objects,
51 commands, two draws and two submits, zero validation errors;
exact center (32,144,96), corner (32,16,16). The host probe's four
color pairs have GL error zero.

### Unit tests

The general .NET suites were built in an isolated clean source
archive of ec74c08d; the unchanged general/native sources were
compiled in Release, 1.5m preset, AArch64 JIT enabled, with .NET 12
and a TMPDIR without a trailing slash. The separate fresh Browser
publish and Browser GLES Wire helper also compile successfully.

| Suite | Result |
| --- | --- |
| Python tests/android | 26/26 |
| Python tests/android/games | 72/72 |
| Python tests/gles | 17/17 |
| Python graphics/bridge | 15/15 |
| Node test discovery (frontend and tests/browser) | 11/11 |
| Node touch queue | PASS |
| Node generated ANGLE manifest (exact final table) | PASS |
| .NET Browser GLES wire helper | 19/19 |
| Fiberish.Tests | 2615 passed, one existing skip |
| Fiberish.X86.Tests | 3277/3277 |
| Podish.Pulse.Tests | 53/53 |
| Fiberish.SilkFS.Tests | 14/14 |
| Podish.Wayland.Tests | 49/49 |
| Podish.PerfTools.Tests | 32/32 |

## Actual 0030 Browser application trials

All trials use the fresh ec74 production publication with the exact
0030 module mounted. The first concurrent Godot and STK starts did
not pass Browser worker bootstrap: the HTTP connection broke while
serving dotnet.js, there was no guest telemetry or ANGLE request,
and the unmodified runner timed out. These failed attempts are
retained separately. Fresh isolated staggered retries use the same
module, runtime and frozen inputs, with no runner changes.

### Godot Squash GLES3

The uninstrumented retry exits zero, `ADMISSION_ONLY`, with the
Compatibility renderer confirmed and no related fatal. The actual
540 x 320 Canvas is no longer missing all Canvas UI: the upright
text **Press Space or Enter to retry** is now clearly visible.
Its SHA-256 is
`5478e4b045409113b0b65906d67656cf57f52e20763dc25e391bbf33549dfa0a`.

However, the upper-left Score appears as black rectangular blocks
rather than readable text; the central letters are yellow with
red backing, the arena remains very dark, and no character is
visible in this game-over capture. The read-only Native Zink
game-over reference instead has a readable black Score: 0, white
retry text, grey ground and red-brown pillars. The player need not
be present after game over, so this still image alone cannot
establish a missing-player rendering defect.

The classification is **PARTIAL_SCENE (retry visible; Score
unreadable)**, not PASS_ENTRY or a gameplay pass. No cap or
validation result is used as a substitute for this visual check.

| Failure marker | 0028 diagnostic | 0029 uninstrumented | 0030 uninstrumented |
| --- | ---: | ---: | ---: |
| Attribute location out of range | 8 | 0 | 0 |
| WGSL parse errors | 0 | 22 | 0 |
| Unavailable GLES opcodes | 0 | 0 | 0 |
| Missing vertex slots | 0 | 0 | 0 |
| Invalid render pipeline | 0 | 3344 | 0 |
| Invalid command buffer | 0 | 3344 | 0 |

On 0030 all matching WGSL warnings/errors, WebGPU validation,
worker/runtime failure and undefined-instruction/SIGILL markers
are zero. The high-location compiler and physical slot blocker is
resolved; the measured residual is a visual rendering defect,
not a reproduced validation failure. This 0030 capture is
kept as an intermediate visual result, not a complete pass.

### Unciv and Shattered Pixel Dungeon

Both unmodified game runners exit 0 on 0030, followed by a
hash-bound operator finish only after reviewing actual Canvas
captures; no game touches were sent. Unciv displays all four
recognizable flags, names, translation percentages and Pick language
button. SPD displays both green torches, title, readable introductory
text and Enter the Dungeon button. These bounded entry regression
gates pass, with zero matching WGSL/opcode/WebGPU or runtime
failure markers. Runner statuses remain `ADMISSION_ONLY` /
`CAPTURES_PENDING_QA`, `compatibility_pass=false`.

| Capture | SHA-256 |
| --- | --- |
| Unciv scene-00 | `343509b9b26c38a42ef23a5e7ce2ec778d6d36cc7699a7887cc65f362a0be91a` |
| Unciv end-admission | `b5c4f41e48af7f0befc0c7ced562be21a8644502c3edbb65c61c92525ae4383a` |
| SPD scene-00 | `94ea6ecb519a22f84f74d3be386acabb80589c4bd66efe564854fb9ed46e1e0f` |
| SPD end-admission | `6006bc6e7b8f210ac623eee2c4816e73a5facfd2d5199ebe7edaff55681a32ec` |

### STK 1.5 on 0030

The 0029 intermediate trial and the 0030 retry both reach the
same recognizable menu seen with 0028. The 0030 runner exits 0 at
499.336 s, with installation and activity start successful, CTS
immersive state read back as confirmed, and 25 focused scene markers.
After the reviewed loading frame, the game reaches its main menu
with the 540 x 320 resolution warning. No in-game touch was sent.
Both actual Canvas captures were opened; the final menu is upright,
with Player, Story Mode, Multiplayer, Addons, toolbar and logo
visible behind the application's own resolution warning.

All matching WGSL, unavailable opcode, location, missing-slot,
invalid pipeline/command-buffer, WebGPU validation, worker/runtime
and SIGILL records are zero. The result is
`ADMISSION_ONLY` / `CAPTURES_PENDING_QA`, not a compatibility,
racing or FPS pass. The resolution warning remains a separate
application-level admission limitation.

| Capture | SHA-256 |
| --- | --- |
| 0030 scene-00 (loading) | `24d08356809c619143930d08eb4b9a112454a6dffdd2b4da0e44f3af39ac01ad` |
| 0030 end-admission (menu) | `7f98a6e11519471af5bb0393d9c2f5801065e762660f5993fee9263ce60fadb9` |

### P03 frame lifecycle on 0030

The first 0030 P03 invocation delivered the actual canvas touch,
completed all producer phases and returned 60 + 1 + 60 strictly
monotonic, consecutive frames. Its phase3 picture was visibly
correct, but the gate failed `GEOMETRY_UNAVAILABLE`: the guest's
dumpsys input frame line was truncated at `frame=[141,`.
This failed gate is retained unmodified.

A fresh retry on the same production runtime and module exits 0,
`PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`:

- 60 + 1 + 60 producer frames, each consecutive and strictly
  monotonic.
- Guest completion and lifecycle pass; real canvas touch is
  delivered, with no guest-control fallback.
- Three of three expected center color and barcode pixel gates pass.
- 473 display queue submissions and 473 completions; actual-present
  rows 61 + 62 + 61.
- No matching WGSL/opcode/WebGPU validation or worker errors.

All three actual images were opened, and show upright beige,
violet and dark-green rectangles with the expected six-cell
barcodes.

| P03 retry capture | SHA-256 |
| --- | --- |
| phase1 | `017a82b91fa22fe4b3bf439067e9ae450732db0cf95656b033f6286eccb6c1fd` |
| touch | `befa4b6eae454ff40a27e4a4f49a305fc219e35ce16f7b3131cbf7ad17101dd0` |
| phase3 | `b6fb4c86b1f4c313611200eb410761c982ba9d105066c1b671a1aa1a3ac5c427` |

## Measured remaining glyph semantics and patch 0031

The 0030 supplemental trial captures the actual Canvas every two seconds
from the app Activity start and retains the corresponding focus
observations. It changes no app or production renderer, sends no
input, and does not pretend to provide keyboard delivery. The earlier
static game-over screenshot missed the player because it was too late:
at +25.2 s the orange player is visible in the middle of the arena;
at +29.4 s the player and two blue enemies are present; at +31.5 s the
retry prompt and enemies are visible and at +33.5 s the models disappear.
The upper-left Score remains black blocks throughout the actual scene.
The focus-confirmed early-14 Canvas SHA-256 is
`f5da3c68faa017460a75994cf0888aefe4b6357d43bf3599056f8326e804c2bd`.
No matching validation errors occurred in this supplemental trial.

The native-GLES Godot 4.3 texture storage uses legacy
`GL_LUMINANCE` and `GL_LUMINANCE_ALPHA` for L8/LA8 images with
identity user swizzle, rather than the desktop-GLES-over-GL RED/RG
mapping with explicit swizzle. The pinned ANGLE WebGPU format table
uses physical R8/RG8 for those formats, but its 0013 sampling-view
logic preserves only legacy alpha's logical channels. Sampling LA8
therefore incorrectly interprets (L,A) as (L,A,0,1), and L8 as
(L,0,0,1). An independent real Chrome probe on 0030 reproduces the
distinctive glyph symptom exactly: uploaded (255,0) and (255,255)
produce opaque red and yellow, rather than white transparent and
white opaque. Ordinary A8, R8 and RG8 stay correct. A separate
LCD blend test passes, so the observed problem is not evidence of
a broken basic constant-color blending path.

Patch **0031** restores the logical legacy unsigned-byte channel
semantics when creating sampling views:

- A8: (0,0,0,A), with the physical alpha byte stored in R.
- L8: (L,L,L,1), using physical R.
- LA8: (L,L,L,A), using physical R/G.
- Explicit GLES user swizzles compose with the logical channels
  before choosing the physical WebGPU view components. Ordinary
  R8/RG8 retain their normal semantics.
- On adapters without optional component swizzle, the format table
  selects RGBA8 using ANGLE's existing L/LA upload and subimage
  conversions. Arbitrary explicit nonidentity swizzle without
  that device feature remains unsupported, now an explicit error
  rather than silently returning an identity sampling view.

The independent probe requires exact upload, sampling and subimage
pixels with the real GPU feature enabled, and again with only the
optional feature advertisement masked so the actual WebGPU device
is requested without it. It is not a mocked rendering result.
On 0030 it fails 0/2 cases (16 wrong L/LA samples while the
16 A8/R8/RG8 samples pass). On 0031 it passes 2/2, 32/32 exact
pixels including composition of explicit user swizzles, with zero
unexpected GLES errors and zero WebGPU errors. The feature-absent
case also verifies the deliberate GL_INVALID_OPERATION on an
unrepresentable nonidentity user swizzle.

```sh
python3 tests/gles/run-webgpu-legacy-luminance.py --module "$module" --chrome "$chrome"
```

The independent 0001–0031 patch apply/check again matches all 41
changed compiled source files. The standard isolated Wasm build
exits zero. The final production runtime replaces only the ANGLE
module from the verified ec74 publication.

| 0031 final module artifact | SHA-256 |
| --- | --- |
| angle-webgpu.wasm | `8b1acf9aa125cc4f7c2d3719e17110d51cf5096170e013971f6859b1953cd6e0` |
| angle-webgpu.mjs | `729c9b44580c8b104817c76d67d37fd5425a5a00d94e101c232e21261c74ca90` |
| gles-commands.mjs | `25d4cf6e52ffe73ccb672bd24ba55f77b09780fe58591cd3f2953aba08bea2cd` |

The eleven existing Browser GPU gates are repeated on 0031, all
11/11 exit zero on the first invocation with zero matching shader,
opcode or validation markers. All ten actual captures are opened
and visually checked again; the expected drawing content is
unchanged from 0030, including the mapping-only black capture.

The other standalone gates are rerun on the byte-identical 0031
module: vertex/Canvas 7/7 (25 exact pixels), legacy luminance 2/2
(32 exact pixels plus negative feature-path check), WGSL 8/8
(19 samples), ES3 11/11, Unciv sampler array 5/5, and AArch64
guest wire 3/3 with exact RGBA (64,128,191,255). All exit zero
and have zero WebGPU validation errors. The 35 previous shader
pairs and six captured Canvas pairs again link 41/41, with all
82/82 emitted WGSL modules accepted independently by Dawn. The
Python/Node suites are repeated on the final source and manifest,
with the same all-pass totals listed above.

## Final 0031 real application visual and regression gates

### Godot: actual glyph atlas, player, Score and retry

A diagnostic-only copy of the final runtime records texture-call
metadata and actual early Canvas frames, without copying texture
payloads or changing app/framebuffer contents. In Godot context 11
the real font atlas upload is GLES texture 93, level 0, 256 x 256,
unsized internal and external format GL_LUMINANCE_ALPHA (6410),
type GL_UNSIGNED_BYTE (5121), exactly 131072 payload bytes,
with identity user swizzle. The matching unique actual RG8
256 x 256 GPU texture has one mip and sampling view swizzle
`rrrg` (R,R,R,G). This directly connects the measured 0031
semantic correction with the app's actual texture path.

The initial uninstrumented 0031 final scene shows readable black
`Score: 0`, correct white `Press Space or Enter to retry`, the
arena and four pillars. No opaque Score blocks or red text backing
remain. No old location, opcode, WGSL, invalid pipeline, missing
slot, WebGPU validation or runtime errors are recorded.
Its exact image hash is
`fd824a338011ec0848d1bb102ad1b4e6abaa1b74a7a30dcfede6c334cba1561b`.
The runner nevertheless returned exit 1, BLOCKED_AT_INSTALL:
the raw guest console split the successful install/start records
across logger messages (`INSTALL_R` + `C=0`, `START_RC=` + `0`).
The actual rendered game and successful app focus are not inferred
from this mechanical gate; its failure is retained without modifying
the runner.

A fresh uninstrumented retry in the same final publication
completes the original gate, exit 0, `ADMISSION_ONLY`, T+318.507 s.
The successful install/start, CTS confirmation and DONE markers
are intact. The final actual Canvas again has readable Score and
white retry text, zero old errors and zero WebGPU validation
records. Its SHA-256 is
`d9b2f13201a56ca9323d828aefd212fab9ca8f8d9da71f2f5fd5e0526cef76eb`.
No gate assertions or guest code were changed.

The final early diagnostic proves the active and game-over scene
elements across time. Each of the following captures has precise
Godot focus/topResumed evidence and was opened and visually reviewed:

| Capture (time since Activity start) | Observed actual scene | SHA-256 |
| --- | --- | --- |
| early-18 (+38.43 s) | Center orange player and readable Score: 0 | `9b53084290cac01469565cd2e07701bb91e22147497413d580861d6281e653b5` |
| early-19 (+40.55 s) | Player, two blue enemies, Score | `904ecdf428deba85bf6291d5f555373f434f54ca71f6e54c9041f2a882b2fb1a` |
| early-20 (+42.665 s) | Game-over white retry prompt, Score and enemies | `9141ca0dff7b182925c94eec8ad8b47944bf02ad3a06ddd9de1bbfeb5e129364` |
| early-24 | Settled game-over, Score and white retry | `ce601995d19d66282f9f9c67d8f6c432d4057b6ecafce6eb577fad863233fede` |

Thus the targeted visual scene-elements gate (player, enemies,
Score and retry text in the appropriate phases) is restored on
0031. The player is absent in the settled game-over frame as
expected. No game input, keyboard retry, or gameplay performance
is claimed. The ground/lighting remains noticeably darker than
the native reference; complete visual parity and general game
compatibility remain separate open issues. This track does not
change unrelated 3D shading to mask that remaining difference.

The 0031 early/texture diagnostic itself exits zero,
`ADMISSION_ONLY`, without matching validation errors or trace POST
failures.

### Unciv and SPD on 0031

Both final 0031 runners exit zero with the same hash-bound,
reviewed entry-screen gate and no game touch. Unciv's upright
language chooser and SPD's title, torches, intro and button
are complete. Both have zero matching GPU/worker/error markers,
with the bounded admission-only status unchanged.

| Capture | SHA-256 |
| --- | --- |
| Unciv scene-00 | `5274fc6b143e4a0f9230468e76e2dd14547ccdfb9df22deed698be55b0ad1423` |
| Unciv end-admission | `aa23b11157e91a31d11bfc94184b125da7da21d68f3cf4359406f17aad5d1b13` |
| SPD scene-00 | `e2a1fa7eeacf281d993e896668aeffcec07c5a81daa18a3efd160bc61265a7f5` |
| SPD end-admission | `0718301ed9449e149c8af6c214675f884f14536a2c064e176bccdab3f3d9e8e2` |

### STK 1.5 on 0031

The original unmodified STK scene runner completes on the exact
final 0031 runtime (exit 0, 573.593 s, 25 focused scene markers,
successful install/start and CTS immersive confirmation). Its
actual reviewed loading scene transitions without game input to
the same main menu as 0028 and 0029/0030. The 540 x 320 in-game
resolution warning is still visible. There are zero old opcode,
shader, attribute, slot, WebGPU validation or worker/SIGILL markers.
No gameplay or time-trial completion is claimed.

| Capture | SHA-256 |
| --- | --- |
| Loading | `c44714f2cea699e14308cc94b37cd7f6cd7370bc5ac7af475f32f34255181a0a` |
| Menu with resolution warning | `6aa1978d5591de0a24e2df5417f4e69844cb292c2ec7732d79dd12a21be63a8b` |

### P03 on 0031

The first 0031 invocation again completes guest/lifecycle, real
canvas touch and all 60 + 1 + 60 producer frames, and all three
pictures were visually correct. Its phase1 mechanical geometry
gate fails because the APP TOUCH_TARGET marker is absent in the
phase1 slice; the later touch marker has the correct rectangle.
This unmodified first failure is retained.

The fresh retry returns 0,
`PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`, with guest and
lifecycle completion, exactly 60 + 1 + 60 consecutive and
strictly monotonic producer frames, actual canvas touch (no
guest-control fallback), and **3/3** pixel QA. Display queue
submitted/completed is 459/459 and actual-present rows are
60 + 61 + 61. All three actual phase captures were opened and
show the expected upright beige, violet and dark-green rectangles
and six-square barcodes. No matching GPU/worker markers occur.

| P03 0031 retry capture | SHA-256 |
| --- | --- |
| phase1 | `8d6a2545c27311ba7f883357c5270375f8d2c6a585b4a06d107c447e93340215` |
| touch | `2dd8a84d0a53bbd9a15e8ddf01d2ccd871ebfe93edd0a44ccd03f6fece7aeb03` |
| phase3 | `49e8ea3b2170b6dc45454495d266e6af3a1640bb161b148e5a0fd1976da0341c` |

## Evidence and integrity

The external evidence directory for this track is
`/private/tmp/podish-browser-attrs.vswhdn/`. It contains the actual
fresh ec74 publication and module copies at each validated patch
level, failed and successful builds, full patch-chain checks,
RED/GREEN independent pixel and shader-replay suites, raw browser
and guest logs, diagnostic records and original actual Canvas
captures. Important locations:

- `stage1/stk-0028/`: initial STK real-game result;
- `layout/`: isolated ANGLE/toolchain build, module snapshots,
  independent patch-chain verification;
- `probes/`: original 0028 Godot trace, 0029 Canvas slot and
  shader trace, 0030 early capture, final 0031 early/texture
  capture, standalone and guest wire results;
- `qa/`: full .NET, Python and Node regression results, eleven
  existing GPU probes on each candidate and final module,
  visual review and frozen-input checks;
- `final-e2e/`, `final-0030/`, `final-0031/`: real application
  trials on 0029, 0030 and final 0031, respectively. The final
  successful normal Godot and P03 trials are `godot-retry/`
  and `p03-retry/`; failed attempts remain separate.

All 22 frozen input digest checks before and after the track
pass (including both named prior module sets and the expected
OCI rootfs/layers/APKs). The canonical 0031 publication also
passes 142/142 recorded runtime file checks. The evidence manifest
`sha256.txt` includes the retained evidence and canonical
published runtimes and is independently checked against its
files. Mutable source/toolchain caches, redundant per-trial runtime
replicas and symlinks are excluded; frozen blobs have independent
digest checks. Host build logs remain external.

The repository diff and guest-facing logs/scripts are checked for
host identity/path leakage (`CLEAN_NO_HOST_INFO`), with raw host
build/debug data excluded from that scan. The staged diff passes
`git diff --check`. No generated WASM, APK, rootfs, native archive
or compiled guest fixture is committed; production changes are
limited to the ANGLE patches and build list/README, two new
synthetic probe pairs and this report.

**Conclusion:** the specific GLES high-location / eight physical
vertex-slot blocker is repaired, and the newly revealed Canvas
shader translation and legacy glyph sampling blockers are also
measurably resolved. Actual Godot character/enemies, readable Score
and retry text are restored in their respective game phases, with
zero matching GPU validation errors. Darker 3D lighting is a
remaining visual difference; full visual equivalence or gameplay
is not established. STK renders its entry menu on both verified
0028 and final 0031; its resolution warning is separate. All
requested regression gates pass on the final module, including
P03 60 + 1 + 60 and 3/3 QA, without weakening any of the original
assertions.
