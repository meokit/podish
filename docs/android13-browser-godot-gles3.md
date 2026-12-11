# Android 13 C02-B: Browser Godot GLES3 / ANGLE WebGPU

## Scope and inputs

This track starts at `0e3f53be`, ANGLE
`3a08fe158c95b95504fc913b3f499951adf1f92a`, and browser patches 0001–0020.
It targets the pinned Godot 4.3 Compatibility `squash-gles.apk` only on
the Browser ANGLE WebGPU path; Native ANGLE/Zink, the APK, Android image,
CPU implementation, game runners and the shared compatibility follow-up
are unchanged. The standard Wasm build script may only be changed to add
new patch entries, as separately approved.

The disposable Stage 2 NFC Browser lifecycle fixture was checked against
its own image manifest and all three layer digests, not the earlier
Stage 2 export (which has a different rootfs digest). Input SHA-256:

| Input | SHA-256 |
| --- | --- |
| Squash GLES | `fa00fa5e04c50503ef5003c8e1cbd39ebbb50bc1416d600ffdc9bc3832fb84f8` |
| NFC Browser OCI image JSON | `c50eafcdb276bde91d7f933a9757f7a0638514cb95ed95845298aa0c98591d36` |
| NFC Browser rootfs tar | `f62004a8a702f6abc2f131be1c729ecc80c9bc335af7f6df269f1eddd039d464` |
| Graphics adapter layer | `80ff9bbbabda7b73d7f2762451b220834ee9a54fc24a552f960bc0b8cb421734` |
| Lifecycle adapter layer | `1857e2c74e5b293a76e7fc8e611865f479bb1fb9ffac5c74c594fa83cdf9a5be` |
| Baseline ANGLE Wasm (0020) | `a350830bdc05a53f420b7216d76f5fd6fbee87a4d4b8af6263e8d79923b21387` |

All toolchain clones and actual modules/publishes are external to the
repository. No cached source directory or existing rootfs is modified.
The GLES opcode mapping is checked against the shared header/generator
contract; the Native GL transport is not changed.

## Actual baseline capture (before production changes)

The diagnostic-only copy of the baseline Browser frontend captures every
GLSL submission and every WebGPU shader module creation, including
structured compilation info and distinct (context, opcode) calls. The
run uses the pinned 0020 Wasm module with actual Apple Metal WebGPU.
The first diagnostic attempt failed because TextDecoder cannot take a
shared-backed view. The corrected retry copies the payload privately
before decoding and is retained separately. Neither diagnostic hook is
included in the production code.

The corrected run with the unmodified game runner and
`--cts-immersive-confirmed` completed admission (runner exit 0, classification
`ADMISSION_ONLY`, not a gameplay pass). The actual 540 × 320 final canvas
was opened and visually inspected: black, no game scene. Its SHA-256 is
`2d9b2255fc552628ede809d1049b302af81b90048d3f58035c81dce2b9a797ab`.
No guest app crash was seen. The production failure is independently
visible in the WebGPU console.

- 216 GLSL submissions overall, including 84 from the Godot context.
- 174 WGSL modules and 174 structured compilation-info responses.
- 66 console WGSL parse error records, corresponding to 33 actual
  modules with errors: 15 unresolved unnamed UBO, 15 missing operator,
  3 invalid sampler parameter type.
- 6,836 invalid pipeline and 6,836 invalid command buffer records.
- Eight distinct unavailable GLES opcodes in the Godot context:

| Opcode | Name |
| --- | --- |
| 208 | glTexImage3D |
| 209 | glTexSubImage3D |
| 213 | glGenQueries |
| 222 | glDrawBuffers |
| 264 | glClearBufferfv |
| 270 | glGetUniformBlockIndex |
| 276 | glFenceSync |
| 281 | glGetInteger64v |

One diagnostic POST of a system-context opcode during startup failed;
there were no shader POST or compilation-info failures. This is
explicitly recorded in the external shader summary. The raw sources
and all diagnostics are retained there rather than embedding app
shaders or generated artifacts in this repository.

The three observed WGSL parser failures are:

```wgsl
if (((ANGLE_unnamed_interface_block_0)._utonemapper) == (0i))
(_umodel_normal_matrix) = (transpose(TODO_Operator(sc17(_umodel_matrix))));
fn _usample_shadow(_ushadow : , _ushadow_pixel_size : f32, _upos : vec4<f32>) -> f32
```

They expose distinct defects in user uniform-block declaration/binding,
matrix inverse translation and shadow sampler function/texture lowering.
A shader parser fix alone would be insufficient for UBO values: the pinned
backend does not construct user UBO bind-group entries. Likewise, a
successful sync export alone would not establish actual queue retirement:
the pinned SyncWgpu backend returns already-signaled for its stub wait.

## Isolated repairs and RED/GREEN probes

All ANGLE changes are patch files against the pinned external source.
The standard build list is extended in order; no previous patch is
replaced. The rebuild uses an independent clone of ANGLE, depot_tools,
Emscripten 5.0.6 and Emdawn. The new patches are:

- **0021**: emit the lowered uniform-interface variable, identify it
  at link by the mapped block name, populate std140 GLES reflection,
  and bind the actual indexed GPU buffer at the correct offset in group
  3. A block shared across shader stages uses the same binding even
  when the stage-local instance names differ. Bind groups are refreshed
  when a buffer changes or is reallocated, including range/base and
  block binding remaps. Unsupported block arrays and row-major layouts
  are not reported as implemented.
- **0022**: implement square matrix inverse for mat2/3/4 through a WGSL
  adjugate/determinant helper. Its operand is evaluated once.
- **0023**: monomorphize sampler function parameters to their actual
  uniform resources and lower explicit shadow comparison sampling
  with a proven zero LOD. It uses real comparison samplers and depth
  views; nonzero/dynamic explicit shadow LOD remains unsupported.
- **0024**: correct ES3 point-size built-in symbol resolution. The
  private value supports ordinary shader reads/writes; WebGPU does not
  provide a variable point-size rasterization output.
- **0025**: lower 2D-array texel fetch coordinates to separate spatial
  coordinates and layer, including texelFetchOffset with the offset
  applied only to the spatial coordinates.
- **0026**: preserve signed and unsigned integer clear values; the
  backend's previous float interpretation could produce NaN and a
  WebGPU validation failure instead of an integer render target clear.

The first RED standalone WGSL cases (anonymous UBO, named UBO, square
matrix inverse) all failed on 0020 with zero pixels. A separate shadow
parameter/projection probe failed with the actual invalid parameter
type. After 0021–0023, all four pass with exact pixels and zero GL and
WebGPU errors. A revealing second RED is the previously masked
`gl_PointSize_` unresolved value, which the point-size read/write
probe reproduces on that intermediate module.

The actual captured Godot GLSL was also independently replayed in Chrome
as 35 program pairs. All 35 link at the GLES interface even on the
baseline; that alone is not evidence of WGSL validity.

| ANGLE patch set | GLES program links | Actual emitted WGSL accepted |
| --- | ---: | ---: |
| 0001–0020 | 35/35 | 37/70 (33 rejects) |
| 0001–0023 | 35/35 | 55/70 (15 newly exposed point-size errors) |
| 0001–0026 | 35/35 | 70/70, zero scope errors |

The 0026 candidate module passes the expanded standalone WGSL probe
(5/5 cases, 11 exact RGBA readbacks): both block types render different
colors after BufferSubData, BufferData reallocation and indexed range
remapping; matrix inverse, projected shadow comparison and ES3
point-size value each render the independently specified pixel.

## GLES3 transport

The export manifest adds reviewed pointer and sync entries and a
64-bit argument signature. The Browser C# session stages guest
name arrays, reflection output, draw and clear attachment lists and
3D image bytes with bounded transfer sizes and unpack parameters.
The worker translates staging offsets to Wasm pointers only while
calling ANGLE. The guest GLsync is an opaque, session-owned token
in a shared-context group rather than a raw Wasm pointer. Its lifetime
is tied to deletion and shared-context teardown. A separate queue
completion record makes fence status and client waits reflect actual
WebGPU retirement; a stub wait result is not used as completion.
Timeout words are reconstructed as a 64-bit integer. The single
WebGPU queue preserves ordering for server waits once the fence's
preceding commands have been submitted.

The 24 selected missing manifest entries fail the old Node gate.
The independent ANGLE/Chrome transport probe fails on the old
module (missing opcodes and UBO parser failure), then initially passes
five basic cases after the first repair. The expanded probe reveals
separate integer-color clear and array fetch/offset failures. With
0026, all ten pass, including:

- real UBO reflection, name/index queries and Base/Range bindings;
- draw-buffer selection, float color clear and invalidate hints,
  depth/stencil clear verified by subsequent draws;
- signed and unsigned integer clear, exact bits including INT_MIN
  and UINT_MAX;
- unique nonzero query object names and deletion;
- queue-backed sync wait/status/delete, 64-bit timeout, real rendered
  pixels and a visible Canvas presentation;
- uploaded 3D volume and 2D array texels, targeted subimage update
  and 2D-array fetch with a spatial offset.

There are zero WebGPU validation errors. The sync presentation's
visible blue swatch was opened and reviewed. The separate .NET
wire helper passes 19/19 checks; the existing manifest regression
and the new Node staging/queue/64-bit checks pass.

The pinned WebGPU backend still lacks functional query results,
compressed image upload/transform feedback and program binary
operations; the new transport does not expose these unsupported
pointer entry points as successes. Query object name generation is
real frontend state, not evidence of query execution. The 3D CPU
upload path rejects pixel-unpack-buffer offsets because the pinned
backend does not consume them.

Track B's separate STK capture observed missing 120 (GetAttachedShaders),
125 (GetFloatv), and 270 (GetUniformBlockIndex). The latter two were
already covered. A focused 120 probe fails against the 0026 candidate
manifest, then passes with the additional export and staging of the
bounded shader-name array and optional count. The manifest grows from
205 to 206 entries without removing or changing any other signature.
The expanded Chrome transport probe is 11/11 on that re-export, and
the AArch64 guest wire probe additionally crosses the actual generated
guest thunks, .NET Browser session, and worker using guest pointers
above 4 GiB. It verifies preserved output tails, nullable shader count,
UBO reflection and range, share-group sync lifetime and foreign-token
rejection, and a real blue Canvas. The 3D CPU payload byte-span calculation
includes unpack skips; tight CPU volume/array uploads and subimages are
pixel-tested. The existing pinned TextureWgpu upload path computes but
does not apply the unpack skip to its upload pointer, so nonzero skip
semantics are not claimed complete.

## Intermediate real Godot trial after 0026

The uninstrumented publication and rebuilt candidate module completed
game admission, but the final 540 × 320 Canvas remained black on visual
review. The original 66 parser errors and eight unavailable opcodes
are now **zero**, and no invalid RenderPipeline is recorded. Distinct
post-parse validation failures are now observable:

- 12 texture view dimension mismatches (2DArray of a 256 × 256,
  six-layer RGB10A2Unorm image, expected 2D).
- 2 missing vertex buffer slot 1 and 3,316 missing slot 2 records;
  3,318 secondary invalid-command-buffer records.
- No guest app fatal or worker/runtime failure.

This is not a successful game rendering gate. The distinction
between shader parsing, resource binding, and actual Canvas rendering
is kept throughout the final validation.

### Second measured binding-stage repair

The sparse-slot reproducer uses enabled locations 0 and 2 (also with an
enabled but unused intervening attribute). On the 0026 re-export,
WebGPU reports the same missing vertex slot and renders no color.
The pipeline builder compacts the enabled vertex layouts, but the actual
buffer binding path indexes by original shader attribute location.
Patch **0027** retains sparse locations in the pipeline descriptor,
leaves empty gaps as null layouts and restricts layouts to the
executable's active attributes. The existing 0017 active-slot
rebinding logic remains independent. ANGLE reports a GLES vertex
attribute limit from WebGPU's vertex-buffer limit, so this mapping
does not claim unsupported extra slots.

Patch **0028** fixes the independently reproduced cube mipmap error:
a one-layer view of a six-layer 2D backing texture must be an
explicit 2D view for the blit shader. Mipmap generation processes
each face/layer separately instead of just layer 0. The change
preserves explicitly requested sampling view dimensions.

On the original module both sparse cases and the cube-mipmap probe
fail (3/3 RED). On the 0028 rebuild all three pass: both sparse
attribute draws have exact green pixels and all six cube-face
mip-level colors match the source colors. No WebGPU validation error
occurs. Disabled active attributes supplied through GLES current
values remain a distinct, unsupported backend feature; they were
not the measured missing-buffer-slot failure and are not silently
emulated by these patches.

## Final verified module and Godot real-device trial

The final standard build contains patches 0001–0028 and the 206-entry
GLES manifest. The final patch-chain verification applies patches
0021–0028 to the 0020 source and byte-compares all 19 changed ANGLE
source files with the compiled checkout; every patch also passes
reverse-apply checking in the fully patched isolated tree.

| Final module artifact | SHA-256 |
| --- | --- |
| angle-webgpu.wasm | `b11fe1d8c43838911c7b0a16acfc37513828e85c1d9d7528d8e859a59dfdb768` |
| angle-webgpu.mjs | `729c9b44580c8b104817c76d67d37fd5425a5a00d94e101c232e21261c74ca90` |
| gles-commands.mjs | `25d4cf6e52ffe73ccb672bd24ba55f77b09780fe58591cd3f2953aba08bea2cd` |

The final Browser publication is from the updated source, with the
same native static archives only where their source is byte-identical.
The managed Browser assemblies are rebuilt. The final stage2 module is
mounted into a byte-identical clone of that publication. All trials use
that exact runtime and module digest.

The final actual 35-program GLSL replay again links 35/35 and accepts
all 70/70 emitted WGSL modules with no scope errors. On this exact
module the complete new WGSL probe passes 8/8 (19 exact pixel samples),
the Unciv sampler-array probe passes 5/5 (10 exact sample pixels), and
the ES3 worker/transport probe passes 11/11 with zero WebGPU validation
errors. The separate highest advertised vertex-location probe (GL
limit 8, bound slots 0 and 7) passes with exact green pixels. The
actual AArch64 guest wire probe is rerun and passes all three checkpoint
groups. Its readback is RGBA (64,128,191,255) and the 540 × 320 Canvas
was opened and inspected as a solid blue swatch.

The uninstrumented Godot v4 trial on the disposable NFC Stage 2 image
returns runner exit 0, `ADMISSION_ONLY`, `compatibility_pass=false`,
not a gameplay pass. The actual final Canvas was personally inspected:
it is **no longer black**; a brown arena plane and four reddish pillars
are visible, but the character, Score/HUD and retry text are absent.
The visual classification is **PARTIAL_SCENE**, not PASS_ENTRY.
The screenshot SHA-256 is
`99d54fca8aa50feacd0f43f202f20a7ca377e6c7caf5a81b8d3f22ca159acdc6`.

Measured final Godot console counts:

| Failure marker | Baseline | After 0026 | Final 0028 |
| --- | ---: | ---: | ---: |
| WGSL parsing errors | 66 | 0 | 0 |
| Distinct unavailable GLES opcodes | 8 | 0 | 0 |
| Invalid render pipeline | 6,836 | 0 | 0 |
| 2D-array/2D binding dimension error | not independently isolated | 12 | 0 |
| Required vertex slot missing | not independently isolated | 3,318 | 0 |
| Invalid command buffer | 6,836 | 3,318 | 0 |
| Guest-related fatal, worker/runtime failure | none observed | none observed | none observed |

The final guest log independently reports the next blocker:
`CanvasShaderGLES3: Vertex shader compilation failed` with
`'location' : Attribute location out of range` at source lines
136–140, 144, 146 and 147 (two specialization failures, 16
location-error records total). The declarations are locations 8–15.
ANGLE's WebGPU-backed GLES caps report
8 vertex attributes (the actual device supports 8 vertex buffers);
the Godot canvas shader declares attributes beyond that range.
This is a GLSL front-end capability/vertex-layout constraint,
not a WGSL parser or missing opcode error. The earlier sparse
location fix does not implement packing multiple attributes into
one WebGPU buffer slot, so increasing the advertised cap alone
would not constitute a valid repair. This next stage is left
explicitly blocked rather than claiming that the partial scene
is a playable Godot result. No game input or FPS claim is made.

## Existing Browser GPU/GLES synthetic regression suite

Each probe below runs on the exact final stage2 module and current
Browser publication; original guest fixtures and assertions are
unchanged.

| Existing probe | Exit |
| --- | ---: |
| Generated GLES3 window, four asynchronous frames | 0 |
| GLES2 client arrays, sparse EBO, pack alignment and pixel readback | 0 |
| GLES3 pack row length/skip, unsupported pack-buffer error, finish fence and draw | 0 |
| GLES3 signed/unsigned scalar/vector shifts | 0 |
| Batched interleaved CLEAR/SRC rectangles | 0 |
| Deferred EBO survives a nonindexed draw | 0 |
| GLES2/GLES3 glyph-alpha bands | 0 |
| Legacy buffer map, partial write/explicit flush/12 MiB upload | 0 |
| Generated buffer map and draw | 0 |
| Standalone EGL/GLES2/GLES3 offscreen host probe, four color pairs | 0 |
| WebGPU Inspector nested worker draw/submit and exact canvas pixels | 0 |

11/11 pass, no matching shader, unavailable opcode or WebGPU validation
error markers. All ten generated canvas/Inspector captures were opened
and reviewed: their drawn shapes/colors match the prior expected
content, and the legacy mapping-only fixture deliberately presents no
image. Differences against prior 540 × 320 captures are confined to
the bottom status/overlay strip when present; the generated map
triangle and Inspector canvas are pixel-identical to their prior
captures. Inspector: 27 objects, 51 commands, two draw and two submit
calls, no validation errors; center (32,144,96), corner (32,16,16).
The host probe has four exact expected color pairs with GL error zero.

## P03 frame lifecycle

The unmodified `run-android-frame-lifecycle-browser.py` on the final
module and NFC image returns 0,
`PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`:

- 60 + 1 + 60 producer frames, all consecutive and strictly monotonic.
- Guest completion, lifecycle and actual canvas touch delivery pass;
  no guest-control fallback.
- Three of three expected center colors and barcode captures pass.
- 457 display queue submissions, 457 completions, with reported
  surface actual-present counts 60 + 61 + 60.
- No matching WGSL/opcode/Dawn error markers.

The three actual canvas images were personally opened: phase1
beige rectangle, touch violet, phase3 dark green; all upright,
with the expected bottom-left six-square barcodes.

| P03 capture | SHA-256 |
| --- | --- |
| phase1 | `f5ef54f4cbfae7939f3adfbcea758699e1dec89313d1d9786c3547f63e3a5ac6` |
| touch | `9ddfef5af1db8146320927c1299685c0224d8517ad251bd11337f044cd9d593d` |
| phase3 | `a18eadab0289388b32ec19ade363ddac4b267e2fb6b28f65359607510658cad6` |

## Unit/regression gate totals

| Suite | Result |
| --- | --- |
| Python tests/android | 26/26 |
| Python tests/android/games | 28/28 |
| Python tests/gles | 17/17 |
| Python graphics/bridge generator | 15/15 |
| Node android-device-config, worker-output-irq, ES3 transport | 9/9 |
| Node browser-touch-queue | PASS |
| Node existing ANGLE generated manifest | PASS |
| .NET BrowserGlesWire focused helper | 19/19 |
| Fiberish.Tests | 2,615 passed, 1 existing skip, 0 failed |
| Fiberish.X86.Tests | 3,277/3,277 |
| Podish.Pulse.Tests | 53/53 |
| Fiberish.SilkFS.Tests | 14/14 |
| Podish.Wayland.Tests | 49/49 |
| Podish.PerfTools.Tests | 32/32 |

The .NET general suites use a separate clean source archive of the
unchanged baseline for the non-Browser projects, Release, 1.5m preset
and AArch64 JIT enabled. The Browser code is separately compiled by the
fresh publication and its wire integration probe. All six general .NET
suites exit zero. The initially combined Node invocation failed when
the new transport test expected an explicitly supplied manifest, so
the test was made discovery-compatible by generating a private
temporary manifest only when an explicit one is not supplied.
Both the old-module RED with explicit manifest and ordinary final
discovery are retained; final default discovery passes 9/9.

## Actual entry-screen application regressions

### Unciv 5.0.5

The pinned APK on the same final publication and NFC image returns
runner exit 0. Both actual scene and end captures were opened and
visually reviewed: upright recognizable UK/French/Indonesian/Italian
flags, readable names and percentages, top translation note and bottom
Pick language button. The scene was finished using the runner's exact
hash-bound operator approval after visual review, with no in-game
touch. The visual entry regression gate passes; runner status remains
`ADMISSION_ONLY` / `CAPTURES_PENDING_QA`,
`compatibility_pass=false`. There are zero matching WGSL parsing,
unavailable opcode, invalid pipeline/command buffer, GPU, worker,
runtime or app-fatal errors.

| Unciv capture | SHA-256 |
| --- | --- |
| scene-00 | `13bcd7eb1911fa7c470f7114c5517c29efe22df000ed0607e8c17ee310571a70` |
| end-admission | `be75f599bd3e2742a98961a1fdff479cc528e37c568728a472900722a9328fac` |

### Shattered Pixel Dungeon 3.3.8

Same final image and publication, runner exit 0, with a hash-bound
operator finish after actual visual review and no in-game input.
Both scene and end Canvas are upright: the title, green torches,
introductory text and Enter the Dungeon button are visible/readable.
The entry regression gate passes. The runner remains
`ADMISSION_ONLY` / `CAPTURES_PENDING_QA`,
`compatibility_pass=false`, not a gameplay claim. There are zero
matching WGSL parsing, unavailable opcode, invalid pipeline/command
buffer, GPU, worker, runtime or app-fatal errors.

| SPD capture | SHA-256 |
| --- | --- |
| scene-00 | `19cd2132f35d7f3773c849aad358e38db79031258b593c6882a386c8802428dd` |
| end-admission | `494d348afd5641fffa6bf9d0bbcaab14359809dbf884c6a2d01d0fcd32bce62d` |

## Evidence and integrity

The external evidence directory retains the baseline raw captures,
structured shader diagnostics and opcode inventory, failed attempts,
intermediate/final module builds, exact shader replays, new and old
synthetic logs and canvas captures, the canonical tested Browser
publication, and all four final real-device trials with their raw
logs, summaries, visual review and screenshot hashes.

The same frozen inputs are checked before and after testing;
the final runtime agent's check is 15/15 for the frozen inputs
(including all layers, signed APKs, old module and manifest),
and 9/9 for the canonical final runtime. The final evidence manifest
`sha256.txt` hashes the retained regular evidence files and exact
canonical publication, excluding mutable toolchain caches, redundant
per-trial publish replicas, symlinks and frozen input blobs whose
hashes are independently checked. Its verification log is separate.
A staged repository diff and guest-facing log/script scan checks for
host identity/path leakage (`CLEAN_NO_HOST_INFO`); the raw host build
logs stay external only. The staged diff passes `git diff --check`.
No generated Wasm, JS binaries, guest images or APKs are committed.

C02-B's specific initial shader and unavailable-opcode blockers are
resolved, as are the two measured resource-binding blockers. P03,
Unciv and SPD pass their bounded regression gates. The Godot arena
is partially visible, but complete game visual admission remains
blocked by the independently identified high vertex-location GLSL
capability limit. Neither the classification nor the acceptance
assertions are weakened to turn that remaining blocker into a pass.

The reproducible standalone guest-wire shell wrapper was also run
end-to-end after the commit hook formatted the C fixture. Its first
attempt encountered the architecture-neutral OCI directory naming
used by the current CLI; the wrapper now accepts that name and the
architecture-qualified variant. A fresh scratch-directory retry
passes all three wire checkpoints, exact RGBA (64,128,191,255) and
guest exit 0 on the final module, with no GPU validation diagnostics.
