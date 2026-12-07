# Unciv 5.0.5: Browser ANGLE WGSL sampler arrays

## Scope and failure

This is a Browser shader translation repair, independent of the native
Zink glyph-atlas failure. The baseline is Podish `e2e90ed3`, pinned ANGLE
`3a08fe158c95b95504fc913b3f499951adf1f92a`, patches 0001–0018,
and the existing Stage 2 hardware-display image. The APK is the pinned
Unciv 5.0.5 package in the game admission catalog. No APK, guest image,
native backend, browser scheduler or GLES transport change is needed.

The prior real Unciv Browser trial reaches the focused Activity but
produces black scene and end captures. Chrome reports an unresolved
`TODO_UNHANDLED_TEXTURE_FUNCTION` at WGSL line 68; invalid shader module,
render pipeline and command buffer validation errors follow.

## Independent failure reproduction and root cause

The standalone probe in `tests/gles/webgpu-sampler-array.html` uses
the exported ANGLE GLES entry points in a surfaceless GLES2 context.
It creates a 16 × 16 FBO and two complete mipmapped textures, with
distinct solid colors per slot and per mip level. The fragment shader
includes a varying-controlled branch:

```glsl
uniform sampler2D tex[2];
uniform float bias[2];
vec4 sampleSlot() {
    if (slot < 0.5) return texture2D(tex[0], uv, bias[0]);
    return texture2D(tex[1], uv, bias[1]);
}
```

The GLSL builtin operation is `EOpTexture2DBias`, with arguments
`(sampler2D, vec2, float)`. The problem is not omission of this
operation: it is already implemented by the pinned translator.
`emitTextureBuiltin` expects a symbol node for argument 0,
whereas a constant-index array element is an `EOpIndexDirect`
binary node with an array symbol and an integral constant.
It returns the placeholder before it reaches the texture operation
switch, including for the ordinary two-argument `EOpTexture2D`.

The unmodified module reproduced the identical Dawn parser error
for both array cases. The exact captured WGSL for the branch was:

```wgsl
if ((ANGLE_input_global._uslot) < (0.5f))
{
  return TODO_UNHANDLED_TEXTURE_FUNCTION();
}
return TODO_UNHANDLED_TEXTURE_FUNCTION();
```

The output module also lacked texture/sampler declarations for the
array: the translator emitted scalar names, but the linker already
expected flattened array element names and removed the mismatched
declarations.

## Actual shader capture

A diagnostic-only copy of the old Browser runtime logged the actual
GLSL bytes passed to `glShaderSource` (copying the shared-memory payload
before decoding it) and the WGSL text passed to
`GPUDevice.createShaderModule`. The original application emitted a
1,703-byte GLES2 fragment shader, not a guessed shader template.
Its key declarations and control flow are:

```glsl
varying LOWP vec4 v_color;
varying vec2 v_texCoords;
varying float v_texture_index;
uniform float u_lodBias[16];
uniform sampler2D u_textures[16];

vec4 getTextureFromArray(vec2 uv) {
if (v_texture_index < 0.5) return texture2D(u_textures[0], uv, u_lodBias[0]);
// ... intermediate else-if cases ...
 else if (v_texture_index < 15.5) return texture2D(u_textures[15], uv, u_lodBias[15]);
}
```

In the actual captured WGSL (line 68), the first branch returned
`TODO_UNHANDLED_TEXTURE_FUNCTION()`, as did the remaining 15 branches.
This confirms the exact `EOpTexture2DBias`/constant-index signature,
rather than attributing the failure to bias support or dynamic resource
indexing. The slot is a varying, not a uniform.

The full raw GLSL and WGSL are stored in the external evidence directory
`unciv-shader-capture/actual-before-00.{glsl,wgsl}`. The diagnostic
capture reproduced the original black scene and unresolved call error.
The first attempted diagnostic hook used a shared-backed view directly
with TextDecoder, which Chrome rejected; that run was stopped, retained
as a failed diagnostic attempt, and repeated with a private byte copy.
No diagnostic instrumentation was included in the production publish.

## Patch 0019

`0019-flatten-wgsl-sampler-array-bindings.patch` changes only the
pinned AST WGSL translator and its uniform declaration generator.
It recognizes a directly indexed array symbol with a constant
in-range integer subscript, emits each array element as a separate
global WGSL texture and sampler, and uses the existing array prefixes
and element index in texture builtin calls. The existing linker
already assigns alternating binding indices and the WebGPU backend
already constructs the corresponding bind group entries. No changes
to that binding layout or to texture unit semantics are necessary.
Scalar sampler names and texture builtin lowering are unchanged.
Nonconstant sampler indices are outside the scope of this patch.

The same probe's generated WGSL after the patch includes:

```wgsl
@group(1) @binding(0) var ANGLE_array_sampler_0_tex : sampler;
@group(1) @binding(1) var ANGLE_array_texture_0_tex : texture_2d<f32>;
@group(1) @binding(2) var ANGLE_array_sampler_1_tex : sampler;
@group(1) @binding(3) var ANGLE_array_texture_1_tex : texture_2d<f32>;
```

```wgsl
if ((ANGLE_input_global._uslot) < (0.5f))
{
  return textureSampleBias(ANGLE_array_texture_0_tex, ANGLE_array_sampler_0_tex, (ANGLE_input_global._uuv).xy, (ANGLE_defaultUniformBlock)._ubias[0i].elem);
}
return textureSampleBias(ANGLE_array_texture_1_tex, ANGLE_array_sampler_1_tex, (ANGLE_input_global._uuv).xy, (ANGLE_defaultUniformBlock)._ubias[1i].elem);
```

The existing `diagnostic(warning,derivative_uniformity);` directive
is retained, not newly added or weakened. Dawn warns that
`textureSampleBias` and `textureSample` require uniform control
flow; in this real varying-dependent branch the warning is expected.
There are no validation errors in the repaired independent draw.
The probe reads interior pixels on both sides of the branch,
not the boundary quad, and verifies that LOD bias still selects the
correct mip level. It does not assert defined derivatives for a
divergent fragment quad, nor replace the GLSL implicit LOD with
a fixed explicit LOD.

## Patch 0020: complete non-void function returns

The unmodified actual fragment function has no final return after its
16 conditional branches. After patch 0019, the application still
failed with Dawn `missing return at end of function` (line 207).
This was independently reproduced by replaying the exact captured
fragment shader with a compatible synthetic vertex shader and 16
distinct textures. GLSL leaves the result of reaching the end of a
non-void function undefined, but WGSL requires a return on all paths.

`0020-complete-wgsl-function-returns.patch` invokes ANGLE's existing
`AddDefaultReturnStatements` AST pass before WGSL expression lowering,
as other ANGLE targets already do. It appends a typed zero return to
non-void functions with no terminal return. Existing return paths
are unchanged; no application or shader-text rewrite is involved.

The exact real fragment replay's WGSL after 0019 contains all 16
separate texture/sampler bindings and `textureSampleBias` calls,
but ends the function without returning a value. For example, the
final replay contains these exact resource declarations and calls
(the intermediate declarations/branches are omitted here):

```wgsl
@group(1) @binding(0) var ANGLE_array_sampler_0_u_textures : sampler;
@group(1) @binding(31) var ANGLE_array_texture_15_u_textures : texture_2d<f32>;
```

```wgsl
return textureSampleBias(ANGLE_array_texture_0_u_textures, ANGLE_array_sampler_0_u_textures, (_uuv).xy, (ANGLE_defaultUniformBlock)._uu_lodBias[0i].elem);
```

After 0020 it also adds the terminal return:

```wgsl
  return vec4<f32>(0.0f, 0.0f, 0.0f, 0.0f);
```

The 16-slot actual fragment replay then renders all 16 distinct
RGBA colors exactly and has no WebGPU validation errors. The
standalone probe now includes scalar and array function-fallthrough
regressions, both failing on the 0019-only module and passing with
0020. This isolates the second failure independently of the first.

| Captured/replayed artifact | SHA-256 |
| --- | --- |
| Actual GLSL fragment | `f2fbfd7064fa8c44300750c4622b802602bd50816492ad179cbec114f5f457fd` |
| Actual original WGSL fragment | `57bc8d6babf86268400840956128d54b39b261bf4d9b3424881e3e47faf64161` |
| Exact fragment replay WGSL, 0019 | `e582f5cc256d56028d06a5ceea84a39efdf6b0c07458ae9dabe07e499a59c1c7` |
| Exact fragment replay WGSL, 0019+0020 | `766ad2366731fa863e96d81a076adc293cd24b4ff584e3f6387a9655b7e490ff` |

## Build and independent verification

A private external copy of the pinned ANGLE/emsdk/depot_tools
checkout was used for a full 294-object Wasm rebuild via
`android/build-angle-webgpu-wasm.sh` for 0019; the same workflow
recompiles the modified translator and relinks the full graph for
0020. Emscripten is 5.0.6.
Chrome uses actual Apple Metal WebGPU (`metal-3`) with JSPI.
The matching Browser WASM was freshly published from a clean
external source archive of `e2e90ed3`, Release, AArch64-only,
1.5m baking preset, Wasm block JIT and Podish boot profiling.
The rebuilt ANGLE module was mounted into the external publish.

| Asset | SHA-256 |
| --- | --- |
| Original ANGLE WASM | `26798850c38dac1bdb54f64fb81f832b275fc51e60a06f396cb84a2d71f47c64` |
| Intermediate ANGLE WASM (0019) | `75f6e3c568c41ff1201d7649f793c3e587be7364b4c988179a90b775dd074be2` |
| Final ANGLE WASM (0019+0020) | `a350830bdc05a53f420b7216d76f5fd6fbee87a4d4b8af6263e8d79923b21387` |
| Rebuilt ANGLE JS module | `b7e97da2de3de3290bd41e8418fe97ab091ce80cb6a1fd75626b3a2d9ef79006` |

Run the standalone probe against each module:

```sh
python3 tests/gles/run-webgpu-sampler-array.py --module "$module" --chrome "$chrome"
```

| Probe | Baseline | 0019 only | 0019+0020 |
| --- | --- | --- | --- |
| Scalar bias | PASS | PASS | PASS, yellow/yellow |
| Array bias, varying slot | FAIL | PASS | PASS, red/blue |
| Scalar missing final return | FAIL | FAIL | PASS, yellow/yellow |
| Array bias, missing final return | FAIL | FAIL | PASS, red/blue |
| Array without bias, varying slot | FAIL | PASS | PASS, red/green |

All fixed pixels have the exact expected RGBA channels and GL error
zero. Chrome did not settle the compilation-info promise during the
bounded diagnostic wait; the probe checks actual WebGPU uncaptured
validation errors, ANGLE's device error log and real rendered pixels
rather than interpreting the promise timeout as a successful compile.
The baseline and intermediate full probes exit 1; the final module exits 0.

Repository unit suites: GLES 17/17, Android 26/26, games 28/28.
The original standalone ANGLE GLES2/GLES3 host probe passes all four
color-pair checks, and the actual WebGPU Inspector worker smoke
passes its draw, submit, pixel and validation gates.

## Final Browser graphics regressions

The final module passes the following existing real Browser probes.
The generated-guest probes use the same prebuilt, read-only fixtures
as the prior graphics regressions; only their external publish's
ANGLE module is replaced. All expected pixel/guest assertions and
process exit gates pass.

- GLES2 client arrays and sparse EBO range, RGBA pack alignment.
- GLES3 pack row length/skip, unsupported pack buffer, GL finish,
  WebGPU queue/fence retirement and presentation.
- GLES3 scalar/vector signed/unsigned shifts.
- Batched interleaved CLEAR and transparent SRC rectangles.
- Deferred EBO binding across a nonindexed draw.
- Four asynchronous Android GLES3 GPU-only window frames.
- GLES2/GLES3 glyph-alpha bands.
- Legacy and generated GLES buffer map (partial writes, explicit
  flush, 12 MiB upload).
- Standalone GLES2/GLES3 offscreen colors and WebGPU Inspector
  nested-worker draw/capture, no validation errors.

The GLES3 readback probe had a transient worker bootstrap failure
while other browsers were starting. The unchanged retry passed.
A generated-map trial used the wrong success marker; the guest
actually printed its success and exited zero, and the unchanged
runner with the correct marker passed. Both attempts are retained.

## Actual application visual acceptance

Unmodified `run-browser-scene.py` with
`--cts-immersive-confirmed` was run against the final module and
fresh Browser publish (Chrome 158.0.8127.108). The disposable guest
uses the pinned APK and Stage 2 image. Both trial captures were
opened and visually reviewed; no unlabeled or in-game control was
pressed. The language selector is no longer black.

- The UK, French, Indonesian and Italian flags are recognizable.
- English (100%), Français (99.9%), Bahasa Indonesia (99.9%) and
  Italiano (99.8%) and their translated labels are readable.
- The rows and labels are upright and the bottom **Pick language**
  button and top translation note are visible.
- The same visual criteria hold in the scene and end captures.
- The final actual trial has zero unresolved WGSL, invalid shader
  module, invalid render pipeline or invalid command buffer errors.
- Shattered Pixel Dungeon 3.3.8 also retains its upright title,
  introductory text and readable **Enter the Dungeon** button.
  Entry rendering only was verified; the previous input issue is
  not within this fix.

| Actual scene capture | SHA-256 |
| --- | --- |
| Baseline Unciv scene (black) | `3d38ff7a77be5ca089caf563c9b00c75b7ee614449106f4ec451f51c96de7138` |
| Baseline Unciv end (black) | `37b4cc31a74389e8128d8e1160ce3f9fdea47ce63b3ee3d82199584ed8b21bb0` |
| 0019-only Unciv scene (black) | `a7c8298d2a22081fc5fb6bbba43f9d89d20c7b48ed479e79ddcb06398676d443` |
| 0019-only Unciv end (black) | `e58408359c5f35319aeb2a457372f93f4577fc2d36bbc979bfd8063df9b3f8e0` |
| Final Unciv scene | `b82253ed10dcae20c8fefe282ae39cd00c81b1371bae4ede7bcc332cc993a75e` |
| Final Unciv end | `7dd322328880010c40a9db1b33ce510f4e09e652233e0c3557bb3676ef8e963a` |
| Final SPD scene | `3b035b70da8401a853427a79d2b2ea7009d606e2a78f9231bd05f5486c1e63ec` |
| Final SPD end | `5045d95f3945420588dca98a3fd15e263809e16545c69788c98daa47971aeff6` |

The game tool's classification remains `ADMISSION_ONLY` and
`compatibility_pass=false`; it does not certify gameplay. The
manual entry visual gate is independent of that classification.
The black-screen translation blocker is resolved. No broader
native-path or input fix is claimed.

## P03 frame lifecycle acceptance

The unmodified `tests/gles/run-android-frame-lifecycle-browser.py`
passes with the exact final module. The first final-module run had
the complete 60 + 1 + 60 producer frames, actual canvas touch,
lifecycle callbacks, touch/phase3 pixel QA, and 464/464 display
queue completions, but the guest kmsg stream split the literal
`CAPTURE_REQUEST=phase1` into two log lines. The existing runner
correctly reported missing phase1 capture and failed. No recovery
was manufactured from another run or by changing the runner.

A single-browser retry with the same module, source, APK, image
and unchanged runner returned zero and
`PRODUCER_LIFECYCLE_AND_HOST_CHECKPOINTS_PASS`:

- 60 + 1 + 60 consecutive producer frames, all strictly monotonic.
- Actual canvas touch delivered, no guest-control fallback.
- Guest completion and lifecycle checks passed.
- Three of three center-color and barcode capture checks passed.
- 461 submitted and 461 completed display queue events; this is
  the whole-display queue count, not a claim of unique continuously
  presented app frames.

| P03 retry capture | SHA-256 |
| --- | --- |
| phase1 | `1a6ea6e079bdbe0300246a0a4a48d12fe0411a9ef4390553746987758e8d09da` |
| touch | `396acff989098166511ca27e87c314e9903271900b8f18595bf8822e406907a1` |
| phase3 | `3b6300fdc3ae2b8571e9b3542a062d515927c1ce7fa5343f7d333eaf98409d57` |

## Evidence and integrity

The external trial directory contains the original logs, raw
captured GLSL/WGSL, exact shader replay, intermediate and final
modules, the actual fresh Browser runtime, both failed and passing
trial logs, original P03 summary and screenshots, and the manually
reviewed Unciv and SPD capture hashes.

Frozen input integrity checks pass for the signed Unciv, SPD and
P03 APKs, the Stage 2 image manifest and all three of its rootfs
layer hashes. The Unciv APK SHA-256 is
`f02e11184b4a0e2b22d963c687a6e189e83dc6310fcb7b6660c09d93b5516209`;
the base image manifest SHA-256 is
`6a0dc4fa2a029a3943a40e806ae8fae3e4e126b1cc68334c89c550700f47930d`.
The fresh Browser native Wasm SHA-256 is
`b78794451e3a9b5e11a79d6b160082620aff805a1d10de42a757287bad0b6be2`.

The external `sha256.txt` enumerates all regular evidence files
and canonical tested runtime artifacts, excluding mutable
toolchain caches, symlinked frozen inputs (verified separately)
and the manifest/its verification log. The committed repository
contains only the translator patches, build-list change, probe
and documentation, with no generated WASM, APK or host-specific
paths.
