# Host ANGLE over WebGPU experiment

The native build pins ANGLE `3a08fe158c95b95504fc913b3f499951adf1f92a`, Dawn `0fcc604ef839dc3681bc7e6d49c97856b739d99b`, and depot_tools `6b4124cfaa6b07ec7c2669ea7280ff554468aec8`. ANGLE's pinned `DEPS` supplies the remaining source and toolchain revisions. The private patch supplies a default platform for builds with WebGPU as their only ANGLE backend. Keep the external sources and libraries in `build_root` outside the Podish checkout. [ANGLE WebGPU backend](https://chromium.googlesource.com/angle/angle/+/main/doc/WebGLOnWebGPU.md) · [Dawn revision](https://dawn.googlesource.com/dawn/+/0fcc604ef839dc3681bc7e6d49c97856b739d99b)

```sh
bash android/build-angle-webgpu.sh "$build_root"
```

The script builds `libEGL` and `libGLESv2`, then runs draw and readback probes in a 16 × 16 offscreen framebuffer. The macOS arm64 build uses Dawn's Metal backend with SwiftShader disabled. ANGLE's current WebGPU EGL config reports a maximum pbuffer width of zero, so the probe uses a surfaceless context with a texture-backed framebuffer.

## Build standalone browser ANGLE

On a build host with Python, Git, CMake, and Ninja, build the browser module and standalone probe page.

```sh
bash android/build-angle-webgpu-wasm.sh "$build_root" "$build_root/browser-angle"
python3 scripts/serve_browserwasm.py --dir "$build_root/browser-angle" --port 8081
```

Open `http://127.0.0.1:8081/probe.html` in a browser with WebGPU and Wasm JSPI. The module includes pinned ANGLE and uses Dawn's Emdawnwebgpu bindings built with Emscripten `5.0.6`. The Emscripten build reuses GN's offscreen ANGLE source graph and generated headers. The browser patch routes ANGLE's WebGPU backend to Emdawnwebgpu and excludes native handle imports. JSPI suspends the ANGLE call for adapter creation, device creation, and readback. Chrome 158 reported the Apple `metal-3` adapter and `ANGLE (WebGPU, WebGPU, )`. Each GLES version rendered and read back two color pairs. The GLES 3.0 case uses `#version 300 es`, immutable texture storage, a vertex array object, and an instanced draw. [Dawn Emscripten bindings](https://dawn.googlesource.com/dawn/+/0fcc604ef839dc3681bc7e6d49c97856b739d99b/src/emdawnwebgpu/README.md)

## Browser Android ioctl

Add `angleWebGpuProbe=1` to the browser Android boot URL to expose `/dev/podish-angle-webgpu` to guest root. The probe ioctl is `_IOWR('P', 0x48, struct draw_triangle)`. Its six little-endian 32-bit words carry the ABI version (`1`), the GLES major version (`2` or `3`, with `0` also selecting GLES2), foreground RGBA, background RGBA, center RGBA output, and corner RGBA output. The low byte of each color is red.

The browser starts a separate GPU worker before booting the guest. The worker keeps one EGL display and WebGPU device and creates one offscreen ANGLE context on first use of each GLES version. Each ioctl sends its own shared reply buffer. The caller waits for up to 10 seconds and discards the worker on timeout. The driver returns `EOPNOTSUPP` when browser WebGPU, JSPI, or the ANGLE module is unavailable.

To run the ARM64 guest probe with the Android API 33 NDK and a published browser build, package it as `/init` and import it into an OCI store. Copy the image directory from `.fiberpod/oci/images` into the browser server's document root.

```sh
mkdir -p "$build_root/probe-rootfs"
bash android/build-angle-webgpu-wasm.sh "$build_root" "$wwwroot/angle-webgpu"
"$ndk_clang" -static -O2 tests/android/angle-webgpu-ioctl-probe.c -o "$build_root/probe-rootfs/init"
tar -C "$build_root/probe-rootfs" --format ustar -cf "$build_root/probe-rootfs.tar" init
dotnet "$podish_cli" --root .fiberpod import "$build_root/probe-rootfs.tar" localhost/angle-webgpu-gles3:dev
cp -R .fiberpod/oci/images/localhost_angle-webgpu-gles3_dev "$wwwroot/angle-probe"
python3 scripts/serve_browserwasm.py --dir "$wwwroot" --port 8081
```

Open `http://127.0.0.1:8081/?android=/angle-probe/image.json&angleWebGpuProbe=1`. The guest verifies `ENOTTY`, `EFAULT`, and `EINVAL`, then submits two triangles per GLES version and compares the returned RGBA samples. On Chrome `158.0.8127.108` on macOS, all four returned the requested colors and the guest exited zero. With the experiment switched off, the guest receives `ENOENT` when it opens the device.

The experimental Chromium `WebGLOnWebGPU` path timed out in Chrome 158, whose implementation lacks the runtime renderer query used for verification. A separate standalone probe also exercised `samplerExternalOES` from an `EGLImage` in both GLES versions. [Chromium 158 WebGPU WebGL implementation](https://chromium.googlesource.com/chromium/src/+/refs/tags/158.0.8127.108/third_party/blink/renderer/modules/webgl/webgl_rendering_context_webgpu_base.cc)

## Android EGL window and hardware composer

Build the ARM64 Bionic EGL/GLES driver and gralloc with the Android API 33 NDK and Mesa 26.2.7 headers. Build the existing HWC bridge with the Android 13 headers. Use `--smoke` to also build the standalone AArch64 EGL window test.

```sh
bash android/build-webgpu-guest.sh "$ndk" "$mesa_source" "$build_root/vendor" --smoke
bash android/build-wayland-hwc.sh "$ndk" "$aosp_source" "$build_root/vendor/hw"
```

Install `egl/libGLES_podish_webgpu.so`, `hw/gralloc.podish_webgpu.so`, and `hw/hwcomposer.podish.so` under `/vendor/lib64`. The ReDroid patch selects them when `androidboot.podish_webgpu=1` and both virtual devices exist. The display path uses SkiaGL. Gralloc implements packed RGBA/RGBX hardware requests and exports one fd per WebGPU texture. CPU lock and protected allocations are unsupported.

The EGL driver acquires a buffer from the Android window, honors its acquire fence, and sends the buffer fd to the host. The host waits for submitted rendering before the driver queues the buffer back to Android. Android's `eglGetNativeClientBufferANDROID` wrapper supplies an `ANativeWindowBuffer` for `eglCreateImageKHR`; the driver passes its fd to the same host. HWC submits its client target through the fd and can retire that target when host presentation completes. The fd owns the allocation across normal Binder duplication and release. [Android 13 EGL window wrappers](https://android.googlesource.com/platform/frameworks/native/+/refs/tags/android-13.0.0_r83/opengl/libs/EGL/egl_platform_entries.cpp)

Build the browser ANGLE files into the published site's `angle-webgpu` directory. Open the Android image URL with `angleWebGpu=1`. The browser transfers the display canvas to the GPU worker. ANGLE renders into the gralloc backing texture. The GPU worker samples that same texture in the canvas render pass and waits for queue completion before reporting retirement. The display ioctl carries a buffer fd in the guest and a texture identifier in the browser worker. The display path has no pixel readback or Canvas 2D upload.

```sh
bash android/build-angle-webgpu-wasm.sh "$build_root" "$wwwroot/angle-webgpu"
```

The window smoke can serve as `/init` in a small ARM64 rootfs. It calls the guest driver through EGL and GLES 3.0 entry points, acquires two real gralloc descriptors using an `ANativeWindow` fixture, compiles a `gl_VertexID` shader, renders twice, and presents each buffer through its fd. The second frame displays an upward-pointing red triangle over blue. This exercises the guest producer and compositor protocol, including the native window's vertical orientation.

`webgpu-bitmap-smoke` uploads a solid color to an EGLImage from a GLES 2.0 context on a worker thread, matching Android's HWUI bitmap uploader. The EGL fence waits for the host queue before the main thread presents the same gralloc buffer. The displayed color verifies that ANGLE submitted the shared EGLImage update and that the browser compositor sampled it.

`webgpu-glyph-smoke` renders black, gray, and white coverage bands using a GLES 2.0 alpha texture and a GLES 3.0 R8 texture with a red-to-alpha swizzle. The GLES 3.0 case changes the swizzle while the texture is still bound and draws a black strip. A device with WebGPU texture component swizzle keeps the glyph atlas single-channel. The GLES 2.0 alpha texture uses RGBA8 backing on devices without that feature.

## WGSL sampler array regression

The pinned translator's texture builtins previously emitted
`TODO_UNHANDLED_TEXTURE_FUNCTION()` for constant-index sampler array
elements. Patch 0019 emits a separate texture/sampler pair for every array
element and uses the existing WebGPU linker naming and binding convention.
Scalar samplers and the existing implicit-LOD and bias lowering are
unchanged. Nonconstant sampler indices are outside this fix.
Patch 0020 uses ANGLE's existing default-return AST pass so that a
GLSL non-void helper with undefined fallthrough emits a legal WGSL
terminal return; all explicit return paths retain their original values.

Run the independent compile/pixel probe on both the old and rebuilt modules:

```sh
python3 tests/gles/run-webgpu-sampler-array.py \
    --module "$build_root/browser-angle" --chrome "$chrome"
```

The probe uses two distinct mipmapped textures and samples either slot
through a varying-controlled branch. It verifies exact pixels for scalar
bias, array bias, array sampling without bias, and the scalar/array
missing-return cases. It checks actual Dawn
validation errors. The existing ANGLE WGSL derivative-uniformity diagnostic
filter remains a warning; no explicit-LOD substitute is introduced.

## Godot GLES3 WGSL and uniform-buffer regression

Patches 0021–0041 extend the browser ANGLE WebGPU build:

- 0021 emits named and anonymous user uniform-block instances from the
  reduced GLSL AST. WGSL group 3 bindings are assigned at program link
  by block name (not the compiler-generated per-stage instance name).
  GLES block/member reflection and the WGSL structs use the same std140
  layout; indexed buffer ranges, buffer replacement, and
  `glUniformBlockBinding` remapping are resolved from current state on
  each draw. User blocks do not change the existing default uniform,
  driver uniform, or texture/sampler bind groups.
- 0022 lowers `inverse(mat2/3/4)` using an adjugate/determinant helper;
  the input matrix is evaluated once. 0023 monomorphizes sampler
  parameters and lowers shadow comparison sampling with a proven
  constant zero LOD to `textureSampleCompareLevel`. It also binds real
  WebGPU comparison samplers and uses depth-only sampling views for
  combined depth/stencil textures.
- 0024 looks up the version-correct `gl_PointSize` built-in, retaining
  the private shader value for assignments and reads without exporting
  an unsupported WGSL rasterization builtin.
- 0025 splits a 2D-array texel fetch's integer coordinate into xy and
  layer inside a typed helper; `texelFetchOffset` adds the offset to xy
  only. 0026 preserves the signed/unsigned integer bits through the
  typed clear shader rather than passing them as normalized clear colors.
- 0027 preserves GLES attribute locations as WebGPU vertex buffer slot
  indices, using null layouts for holes and excluding enabled arrays that
  the program does not consume. This matches the slots bound by the
  existing context code instead of compacting them into a different order.
- 0028 selects a 2D view for a single layer of a cube or array texture
  when the view dimension was unspecified, and generates mipmaps for
  every face/layer rather than only layer zero.
- 0029 removes the one-GLES-location-per-WebGPU-slot restriction from
  0027. The device's vertex-attribute limit, bounded by ANGLE's 16
  locations, becomes the advertised GLES capability. Each draw constructs
  a dense layout over active shader inputs: compatible attributes using the
  same VBO, stride and vertex/instance stepping share one binding with a
  four-byte-aligned base offset. Relative offsets, formats, step mode and
  compact slot assignment participate in the render-pipeline cache key;
  buffer identity and the base offset are rebound from current VAO state.
  Inactive arrays do not consume slots. Client memory and formats requiring
  conversion are copied into interleaved staging streams. If independent
  bindings exceed the device's slot limit, those sources are similarly
  grouped into vertex and instance streams; non-unit divisors are expanded
  to per-instance values and streamed vertices retain their original
  draw/index positions. Disabled active arrays use a constant zero-stride
  stream backed by GLES current values. Staging copies may require
  synchronous readback of GPU buffers; direct compatible layouts do not.
  Oversize/unrepresentable staging is rejected explicitly, rather than
  submitting an invalid WebGPU pipeline. This is not a claim of complete
  GLES conformance for unrelated unsupported draw or texture operations.
- 0030 lowers GLSL boolean-mask `mix` to WGSL `select` and preserves
  explicit flat vertex-to-fragment varyings (including integer and float
  inputs) as `@interpolate(flat)`, separate from vertex attributes and
  fragment outputs. It leaves numeric mix unchanged. WebGPU uses its
  provoking-vertex convention; GLES last-provoking-vertex emulation for
  primitives whose flat values differ per vertex is not part of this
  patch.
- 0031 restores the logical RGBA sampling values of legacy unsigned-byte
  luminance and luminance-alpha textures. Compact R8/RG8 storage is sampled
  as `(L,L,L,1)` / `(L,L,L,A)`, composing any explicit GLES component
  swizzle with this mapping. Devices without texture-component-swizzle
  expand A8/L8/LA8 uploads and subimages to RGBA8 using ANGLE's existing
  converters; default sampling remains correct. Arbitrary user swizzles
  still require the device component-swizzle feature and report a GLES
  error rather than silently using identity. Native R8/RG8 formats keep
  their ordinary channel semantics. Floating-point legacy formats are
  outside this specific repair.
- 0032 implements GLES triangle fans as real WebGPU triangle lists. The
  previous WebGPU draw entry points returned success without issuing a
  draw; Luanti's GLES2 menu submits four-vertex fans. The emulation emits
  absolute uint32 indices, preserving winding, nonzero first vertex, EBO
  byte offsets, instancing and fixed-index primitive restart segments.
  It uses staging and the existing deferred index binding, without
  changing the guest's VAO/EBO state. Oversized generated index streams
  are rejected; empty fans do not consume placeholder indices. Flat
  varying last-vertex semantics remain subject to the 0030 limitation.
- 0033 derives the pipeline's effective front-face winding from the same
  current framebuffer/clip-origin Y sign used by the vertex shader.
  Bottom-origin GLES FBO storage needs the inverse winding from an
  imported top-origin window. This preserves both face culling and the
  fragment shader's `gl_FrontFacing` without modifying GLES state.
  It also handles switches between target types without a new
  `glFrontFace` call, and only invalidates the pipeline when packed
  winding actually changes. The standalone ES3 checks compare exact
  front/back colors and culling on both target types.
- 0034 preserves texture contents across GLES base/max mip-level changes.
  The actual compatible mip range determines physical allocation; a raw
  `GL_TEXTURE_MAX_LEVEL=1000` no longer destroys a fully populated small
  texture. Sampling views use the selected logical range. When uncompressed
  single-sample storage must be replaced, unchanged defined old levels
  retain their GPU texture handle in the subresource update queue until
  copied into replacement storage, before pending subimage uploads/clears.
  Incompatible redefinitions do not restore stale content; generated mip
  levels are overwritten by the generator. Compatible level definitions
  are compared to that physical mip, not the base dimensions. This is not
  a claim of full conformance for physically block-compressed or
  multisampled texture respecification.
  An actual 960×540 Godot Inspector capture established the observed failure:
  the retry rectangle's ordinary alpha-blending pipeline sampled a newly
  recreated 4×4 all-zero RGBA texture, despite three previously uploaded
  opaque-white mips. GLES trace showed repeated filter and
  `GL_TEXTURE_MAX_LEVEL` 0↔1000 transitions. The ES3 probe adds exact
  readback cases for max clamp/growth, logical base/max views, restored
  disjoint levels, pending subimages, compatible/incompatible redefinitions,
  and mipmap generation that preserves prior base contents.
- 0035 advertises the supported GLES2 full NPOT texture extension and
  is covered by the dedicated NPOT texture pixel gate. It does not
  overlap the 0034 texture-storage implementation.
- 0036 derives the bind-group layout for 32-bit float textures from
  their actual physical WebGPU formats and enabled device feature,
  rather than just the GLSL sampler declaration. With no enabled
  float32-filterable feature, R32/RG32/RGBA32 float textures use
  UnfilterableFloat and an actual non-filtering sampler. The linked
  program caches pipeline/layout variants by the flattened binding
  signature and invalidates the current pipeline when that signature
  changes. Ordinary filterable textures and comparison samplers retain
  their existing behavior. No unsupported filter is silently changed;
  GLES incomplete-texture handling continues to apply.
- 0037 uses the corresponding non-filtering layout for ordinary
  depth sampling. Combined depth/stencil texture sampling already
  creates a depth-only view (0023); this patch leaves framebuffer
  attachment aspects unchanged and comparison sampling retains Depth
  plus a comparison sampler.
- 0038 emits an empty WGSL default branch only when a GLSL switch
  lacks one. An unmatched selector therefore executes no case body;
  explicit defaults and grouped case labels are preserved. Nonempty
  GLSL case fallthrough remains outside this targeted default repair.
  The ES3 pixel suite includes texture rebinds, actual sampler-object
  overrides, incomplete float texture control, linear RGBA8 sampling,
  ordinary and comparison depth samples, and fragment/vertex switch
  selectors (including nested switches).
- 0039 chooses depth and stencil read-only render-pass access from the
  actual GLES depth/stencil write state. The command buffer closes a
  pass before a draw changes either aspect's write access; an aspect
  that will be read-only has no load/store operations, and deferred
  clears on it are issued separately before the draw. This allows
  sampling the read-only depth aspect of the still-attached texture,
  without claiming that simultaneous sampling and writing is valid.
  The probe checks ordinary sampled depth, a subsequent writable
  depth/stencil draw, and reentry to a read-only pass with updated
  depth and preserved stencil data.
- 0040 separates the logical GLSL std140 member extent from trailing
  padding required by WGSL uniform structs. GLES block reflection and
  client buffer/range validation use the actual member extent. Uniform-
  capable WebGPU allocations have physical 16-byte alignment padding
  beyond their unchanged requested GLES size; the bind group and its
  minimum size use the padded extent only if it fits real backing
  storage. Padding is not an accessible shader member. A 9-mat4 plus
  vec2 block (584 logical bytes, 592 physical bytes) is tested at a
  base binding and an aligned nonzero range offset, with correct
  reflection and exact pixels; a range missing the last member is
  still rejected.
- 0041 applies the already checked source byte skip in CPU texture image and
  subimage uploads before the row/depth-pitch-aware staging load. Null data,
  empty extents, PBO handling, and transfer limits remain unchanged. The
  standalone padded 2D/volume cases and the actual 64 MiB wire fixture
  verify exact pixels rather than merely successful calls.

The focused standalone compiler/pixel checks exercise anonymous and named
std140 uniform blocks (including cross-stage use, buffer mutation and
replacement, and range/binding remapping), square matrix inversion,
projected depth comparison through a sampler-taking helper,
`gl_PointSize` writes/reads during a triangle draw, sparse active vertex
slots (including enabled but inactive arrays), and mip level two of all
six independently colored cube faces:

```sh
python3 tests/gles/run-webgpu-godot-wgsl.py \
    --module "$build_root/browser-angle" --chrome "$chrome"
python3 tests/gles/run-webgpu-triangle-fan.py \
    --module "$build_root/browser-angle" --chrome "$chrome"
python3 tests/gles/run-webgpu-godot-es3.py \
    --module "$build_root/browser-angle" --chrome "$chrome"
python3 tests/gles/run-webgpu-vertex-attrs.py \
    --module "$build_root/browser-angle" --chrome "$chrome"
python3 tests/gles/run-webgpu-legacy-luminance.py \
    --module "$build_root/browser-angle" --chrome "$chrome"
```

Each check requires the expected readback pixels and no WebGPU validation
errors; a shader-link flag alone is not a pass.

The UBO implementation covers the non-array, column-major user blocks
used by the captured Godot shaders, not all GLES3 interface-block
layouts. Arrays of uniform blocks and row-major matrix storage are
outside this fix. Nonzero or dynamic explicit shadow LOD is not silently
converted to zero. The private point-size value does not implement
variable-size point rasterization; that would require separate geometry
emulation. The 0029 vertex probe exercises sparse locations 0/9/15,
16 interleaved inputs, mixed vertex/instance stepping, independent
sources requiring repacking, and typed current values for disabled arrays.
The 0030 cases add boolean-mask mix and flat signed, unsigned and floating
varyings across real vertex/fragment shader interfaces.
They check the actual WebGPU layout and exact pixels; the device exposes
16 vertex attributes across at most eight buffer slots.

- 0042 adds native ASTC LDR texture uploads (all 14 footprints, linear and
  sRGB), immutable storage, block-row staging, array/cube layers, unpack
  buffer offsets, and compressed mip preservation. The ANGLE display only
  exposes LDR when the actual WebGPU device has both
  `texture-compression-astc` and `texture-compression-unaligned`; the latter
  is necessary for arbitrary GLES logical dimensions. No HDR, sliced-3D, or
  other codec is enabled here, and devices missing either feature remain
  unsupported rather than advertising an incomplete fallback. See
  [the ASTC conformance report](../../docs/android13-astc-ldr.md).

- 0043 uses the pinned Emdawn `wgpuBufferWriteMappedRange` for ordinary
  CPU 2D RGBA8 uploads only when the source row/depth pitches and the
  256-byte-aligned WebGPU staging layout are exactly equal, without
  conversion or unpack overrides. This writes the actual mapped range
  instead of allocating a Wasm shadow; staging, unmap and queued
  buffer-to-texture copy are unchanged. Padded rows (including the
  2160-pixel RGBA8 wallpaper layout), conversions, PBOs, compressed
  textures and non-Emscripten backends retain the original path.

- 0044 extends the exact-layout optimization to ordinary, tightly packed
  CPU RGBA8 sources whose destination requires row padding. The private
  Emscripten helper maps one newly created CopySrc/CopyDst staging buffer,
  validates its type/state/size, source heap span and exact row pitch,
  and writes each source row directly into the actual WebGPU mapped range
  with zero padding. It introduces no intermediate repack, guest ABI or
  exported GLES API. The existing ANGLE unmap/queued copy lifecycle and
  0043 aligned path remain; map/copy errors discard the update. Small,
  converted, PBO, unpack-override, compressed and other unsupported
  layouts retain their existing paths.

- 0045 adds a private host-only, call-scoped external source for ordinary
  tightly packed CPU RGBA8 2D image/subimage uploads. It carries only a
  source token and size (not a pointer). A separate entry uses the same
  ES2/ES3 validators with explicit external data presence, checked size,
  normal state synchronization, texture lifecycle and staging queue.
  The existing bounded SAB view is consumed directly into a newly mapped
  WebGPU staging allocation, with exact aligned or padded row placement.
  The token is single-use and cleared in all cases. Unsupported calls
  fall back before touching GL state; executed GL validation/error
  cases are never retried. Guest commands, PBO/ASTC, readback, GL map and
  the original CPU pointer path are unchanged.
