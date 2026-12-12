# Generated GLES core bridge (stage two)

> Historical milestone record. Previous transport/fallback comparisons are
> evidence from that stage, not current options. Current configuration and
> removal status: [host Vulkan and compositor](host-vulkan-apple.md) and
> [Android WSI](direct-vulkan-android-wsi.md).

The [Vulkan discovery/resource prototype](direct-vulkan-bridge.md) introduced a
compiler-free AArch64 ELF writer. Stage two extends that writer to both GLES
guest ABIs and adds a Vulkan session lifetime gate. It does not extend the
Vulkan API beyond the first-stage prototype.

For the opt-in native Host Zink backend and common GPU presentation plan, see
[Direct Host GL](direct-host-gl.md).

## Build and runtime selection

The single `GenerateGraphicsBridge` MSBuild target in `Podish.Core.csproj`
invokes the same Python standard-library generator for all supported guest
profiles:

| Profile | Embedded resource | Guest SONAME |
|---|---|---|
| Native with AArch64 | `Podish.Graphics.libvulkan-podish.so` | `libvulkan-podish.so` |
| Includes i386 | `Podish.Graphics.i386.libGLESv2.so.2` | `libGLESv2.so.2` |
| Includes AArch64 (native or browser) | `Podish.Graphics.aarch64.libGLES_podish_thunks.so` | `libGLES_podish_thunks.so` |

The output directory is intermediate build storage. The resource is
deterministic and includes no imported guest library, dynamic relocation,
or generated compiler object. `graphics/bridge/elf.py` emits ELF32/ELF64,
a SysV hash table, exported dynamic symbols, RX text, an aligned RW segment
with eight bytes of descriptor cache, and a non-executable stack. The
Vulkan ELF stays byte-identical. `WithCulture=false` prevents MSBuild from
mistaking the `.so.2` suffix for a Somali culture resource.

```sh
dotnet build Podish.Cli -c Release
python3 graphics/bridge/generate.py /tmp/libGLESv2.so.2 --gles i386
python3 graphics/bridge/generate.py /tmp/libGLES_podish_thunks.so --gles aarch64
```

The generation step needs Python 3 only. The normal host emulator build
still has its existing requirements.

### Native (IA-32)

The existing native GLES path still defaults to files from
`PODISH_GLES_GUEST_DIR`. To use the embedded generated core in place of the
original `libGLESv2.so.2`, while preserving the EGL/GBM adapters:

```sh
PODISH_GENERATED_GLES=1 PODISH_ANGLE_DIR="$host_angle" \
    PODISH_GLES_GUEST_DIR="$guest_glue" \
    dotnet Podish.Cli/bin/Release/net12.0/Podish.Cli.dll run --rm --gles \
    --rootfs "$rootfs" -- /usr/local/bin/podish-gles3-probe
```

Existing `libEGL.so.1` and `libgbm.so.1` binaries can be reused.
Alternatively, `graphics/build-generated-glue.sh OUTPUT_DIRECTORY` builds
just those two platform adapters using Zig, linked against the generated
GLES core. The core file in that output is needed at glue link time; Podish
uses its embedded copy at runtime when opted in.

### Native AArch64 (headless and shared GPU producer profiles)

The previously generated AAPCS64 ELF now runs against the same native
C# Host GL dispatcher as i386, for either ANGLE or KosmicKrisp-backed
Zink. The host selects the frame width from the actual guest
architecture, preserves pointer-width operands and outputs, and mounts
the AArch64 core at the same read-only path as the browser profile.
A native split adapter is built via
`graphics/build-android-generated-glue.sh NDK MESA_SOURCE OUTPUT`.
Tests use the real Bionic linker, shader and VBO/client-array GPU draws,
high addresses above 4 GiB and guest threads. The shared GPU profile also
negotiates BGRA Android producer windows and exercises real native-window
callbacks plus the production HWC Wayland client. Stock BufferQueue,
SurfaceFlinger and native-buffer EGLImage remain later gates. See
[Direct Host GL slice 5](direct-host-gl.md#slice-5-native-android-producer-only-pgr1-window).

### Android browser

When the existing `angleWebGpu=1` hardware path is enabled, Podish makes the
AArch64 resource available read-only at
`/run/podish-gles-generated/libGLES_podish_thunks.so`. An explicit core client
can load it using Bionic `dlopen`, call `pg_call` to negotiate and bind a
context, and resolve ordinary GLES entry points with `dlsym` or
`pg_get_gl_proc`. The existing monolithic Android HAL does not load it.

The optional split HAL build produces the same guest-facing EGL adapter
SONAME and an independent core dependency:

```sh
android/build-webgpu-generated-glue.sh "$ndk" "$mesa_source" "$output"
```

- `egl/libGLES_podish_webgpu.so` contains existing EGL, Android window and
  Wayland guest code, and has a DT_NEEDED on `libGLES_podish_thunks.so`
  with `$ORIGIN` RUNPATH.
- `egl/libGLES_podish_thunks.so` is generated without the NDK. Install the
  split files under `/vendor/lib64/egl`. Browser startup recognizes the
  distinct core filename (a regular file marker suffices) and binds its
  embedded resource over that file read-only; the image's old monolithic
  HAL is not overwritten or selected automatically.
- `hw/gralloc.podish_webgpu.so` is unchanged and still built with the NDK.

Here the Android NDK is needed for the guest-only adapters, not to generate
or embed the GLES library. The legacy `android/build-webgpu-guest.sh` remains
unchanged. Keep it as the default Android HAL until full-system split HAL
acceptance passes.

## ABI and state

`graphics/bridge/abi.py` parses the same 246 GLES declarations and their wire
ordering for the native C/C# generator, the browser export generator, and
the two ELF emitters. The generated libraries export all 246 core GLES
functions, `pg_call`, `pg_get_gl_proc`, and the two EGLImage target extension
functions: 250 exports. The export comparison against the legacy native
DSO and against the union of split Android DSOs found no missing or extra
symbols relative to the original builds.

The legacy ioctls remain `0xc0305047` (12 32-bit words) and
`0xc0605047` (12 64-bit words). Operation and eleven argument words retain
their established layout; the signed int result overwrites argument zero.
The table-driven adapters are:

- IA-32 cdecl: consume stack arguments, including raw float bits, mask
  byte-sized booleans, and preserve the low/high words of GLuint64.
- AAPCS64: independent integer and FP register allocation, 32-bit scalar
  zero extension, 64-bit pointer/offset/size values, and stack-spilled
  integer arguments. GLuint64 is intentionally split into the original
  two 32-bit wire words, each in a 64-bit slot.
- Return adapters: scalar/int results unchanged; GLboolean returns true
  only for positive status, GLsync returns NULL for nonpositive status,
  and glMapBufferRange passes an extra guest pointer-width output slot
  and returns the mapped guest address only on success.
- glGetString/glGetStringi use additive opcodes 22/23 with arguments
  `name,index,output-address`. Host C# queries the real graphics driver
  or the browser's existing WebGPU command and caches the string in
  bounded guest-owned VMAs. No native/JS pointer is returned. Legacy
  opcodes 135/266 and their copy-out ABI still work. A cache hit avoids
  repeating the driver/JS string query, and the same context/name/index
  retains its address until session teardown.

The guest core has no libc or TLS dependency. Its transport performs the
existing synchronous ioctl using regular syscalls and a small atomic
`(pid, fd+1)` cache. First call opens the descriptor with CLOEXEC.
Concurrent threads installing a descriptor use a compare/exchange;
losers close their own temporary file. A forked child sees a different
PID, opens its own session, and closes its inherited reference after
successfully installing the replacement. Normal calls use one graphics
ioctl plus getpid, as required for fork ownership; no per-call open/close,
heap allocation or host function address crosses the wire. Host context/
surface ownership, buffer-mapping staging and native driver dispatch stay
in the existing C# implementations.

The browser root worktree's pending pointer whitelist additions
(glMapBufferRange and glGetBufferPointerv) use the existing opcodes
232 and 221, and unmap/flush use 220 and 233. The generated AArch64 wire
does not invent a new mapping protocol: it emits exactly the legacy
arguments and a full-width output slot. The new string opcodes are
separate and do not alter the whitelist. The pending root changes were
read for compatibility but not applied to this worktree; the baseline
browser backend does **not** yet support those actual mapping calls.
The wire oracle covers both mapping return widths and flush/unmap; Native
ANGLE's real ES3 probe covers the actual map lifecycle. The merged
browser buffer-map smoke remains an integration gate.

## Remaining guest platform glue

The previous C transport and generated C GLES wrappers are no longer
needed for the opt-in split core libraries. Some guest code cannot
simply be executed by the host: Android native-window callbacks are guest
function pointers, dequeue/queue and acquire fences operate in the
guest framework, Wayland calls guest libwayland-client and its callbacks,
and GBM/gralloc create guest-visible native handles and fd ownership.
EGL also maintains guest API-facing wrapper objects, configuration and
thread-local error state. These tested adapters remain C rather than
being replaced with stubs or treating guest callback pointers as native
host addresses. Their build still needs Zig/NDK; the core resource path
does not. A future phase can move more non-platform EGL bookkeeping
to a host ABI, with independent parity tests before replacing these
adapters.

## Reproduction

Structural/deterministic checks (no guest compiler):

```sh
python3 -m unittest discover -s graphics/bridge -p 'test_*.py' -v
python3 graphics/generate.py --check
python3 android/angle-webgpu/gles-exports.py \
    graphics/guest/include/GLES3/gl3.h /tmp/gles-commands.mjs
node graphics/bridge/test_angle_manifest.mjs /tmp/gles-commands.mjs
dotnet msbuild Podish.Core/Podish.Core.csproj -t:GenerateGraphicsBridge -p:Configuration=Release
llvm-readelf -h -l -d -s /tmp/libGLESv2.so.2
llvm-readelf -h -l -d -s /tmp/libGLES_podish_thunks.so
```

Bionic dynamic linker and wire oracle (test-only API 33 NDK and extracted
Android 13 runtime needed):

```sh
dotnet build tests/graphics/GeneratedGlesWireHost -c Release
wire_host="$PWD/tests/graphics/GeneratedGlesWireHost/bin/Release/net12.0/GeneratedGlesWireHost.dll"
tests/android/run-generated-gles-wire.sh "$wire_host" "$android_root" "$ndk_clang"
tests/android/run-generated-gles-wire.sh "$wire_host" "$android_root" "$ndk_clang" \
    "$output/egl/libGLES_podish_webgpu.so"
```

The native test host registers an explicitly test-only GLES virtual device.
The guest uses real Bionic dlopen/dlsym, the embedded library, and actual
guest execution, with the wire oracle verifying FP scalars, a stack-spilled
pointer, 64-bit size/offset and split timeout, buffer-pointer return, GLboolean,
stable guest string address, invalid indexed string result, and fork descriptor
ownership. The split variant also verifies `eglGetProcAddress` resolves to
the actual generated symbol through DT_NEEDED.

Actual Chrome WebGPU core smoke (test-only NDK static compiler, published
site and ANGLE WebGPU module needed):

```sh
mkdir -p "$probe_root"
"$ndk_clang" -static -O2 -Wall -Wextra -Werror \
    -DPODISH_GLES_STATIC_TEST_LOADER -Igraphics/guest/include \
    tests/android/generated-gles-probe.c -o "$probe_root/init"
tar -C "$probe_root" --format ustar -cf "$probe_root.tar" init
dotnet "$cli" --root .fiberpod import "$probe_root.tar" localhost/generated-gles-probe:dev
cp -R .fiberpod/oci/images/localhost_generated-gles-probe_dev "$wwwroot/generated-gles-probe"
node tests/android/run-generated-gles-browser.mjs "$wwwroot" generated-gles.png
```

Build ANGLE and publish the site as in
[Android WebGPU instructions](../android/angle-webgpu/README.md). The probe
loads the embedded relocation-free ELF, negotiates GLES3, queries all
three string types, uploads a buffer and texture, compiles and links
real shaders, and draws/presents a red triangle over a dark blue
background. The screenshot is cropped to the Android display; verify
pixels with the following test-only Python/Pillow command:

```sh
python3 - <<'PY'
from PIL import Image
im = Image.open("generated-gles.png").convert("RGB")
assert im.getpixel((im.width // 2, im.height // 2)) == (255, 0, 0)
assert im.getpixel((10, 10)) == (32, 64, 128)
PY
```

### Browser GLES2 client-array transport

Some real Android engines mix VBO-backed sprites with CPU-side interleaved
vertex arrays for text. Shattered Pixel Dungeon 3.3.8's RenderedText
uses this path. The Browser bridge previously treated all
`glVertexAttribPointer` addresses as Wasm-width VBO offsets and rejected
unbound arrays, leaving incorrect attributes in use. The native ANGLE
GLES2 context actually supports client arrays.

The bridge retains logical guest attribute layouts (full-width guest
addresses), queries actual active array state and stages only the
necessary bytes for each draw as one bounded worker payload. An internal,
non-guest-callable helper calculates the indexed range from the actual
ANGLE element buffer, including its native buffer readback/cache.
GLES2 does not expose core glMapBufferRange; do not invent a buffer
shadow or assume the maximum index equals the count. The worker sets native
client pointers to staged Wasm memory only for the real ANGLE draw, resets the client
pointer to null before freeing staging, and preserves the actual VBO
binding. Guest GL buffer offsets are still forwarded normally. This
scope handles ES2 default vertex arrays only; it does not advertise
additional guest GL extensions or ES3 client pointer support.

Build the matching Wasm ANGLE module and Browser runtime as above, then:

```sh
mkdir -p "$client_root"
"$ndk_clang" -static -O2 -Wall -Wextra -Werror -Igraphics/guest/include \
    tests/android/generated-gles-client-arrays-probe.c -o "$client_root/init"
tar -C "$client_root" --format ustar -cf "$client_root.tar" init
dotnet "$cli" --root .fiberpod import "$client_root.tar" localhost/generated-gles-client:dev
cp -R .fiberpod/oci/images/arm64@localhost_generated-gles-client_dev "$wwwroot/generated-gles-client"
GLES_PROBE_IMAGE=/generated-gles-client/image.json \
GLES_PROBE_EXPECTED='PASS: GLES2 client arrays and real sparse EBO range on Browser WebGPU' \
  node tests/android/run-generated-gles-browser.mjs "$wwwroot" client-arrays.png
python3 tests/android/check-client-arrays-screen.py client-arrays.png
```

The real static Bionic probe uses a high guest mapping, two interleaved
attributes, a VBO-bound global state after client registration, and
a sparse actual EBO updated with BufferSubData. It exercises drawArrays,
buffered and unbuffered drawElements, a rejected out-of-range EBO,
guest pointer query and GL binding preservation. The actual canvas
must show separate red, green and yellow triangles. The old runtime
fails the client pointer query. This synthetic fixture is not game
visual QA or a performance benchmark.

The static fixture loader is deliberately restricted to these
dependency-free, relocation-free ELF files. It is not used by production
guest code. The equivalent dynamic Bionic executable stalled before main
in the browser's Android dynamic-startup path, both as init and as a child
of a static launcher. Its real dynamic linker ABI is instead tested by
the native wire oracle above. This distinction is important: the Chrome
test exercises the actual generated AArch64 bytes on WebGPU, not the
complete split Android HAL or browser Bionic loader path.

## Acceptance on Apple M5 Max, 2026-12-05

Base: `785aa4a8`. Native and browser managed builds reused already-built
baseline emulator libraries, with `FiberishSkipNativeBuild=true`.
No root graphics/input changes were applied.

| Gate | Result |
|---|---|
| Structural tests | 4/4 passed |
| Generation with PATH containing only Python and sh | MSBuild exit 0; repeat images identical |
| Export parity | IA-32 250/250; Android legacy vs split union 307/307 |
| Real Native ANGLE via generated library | Existing GLES 3.0 probe passed using original EGL glue and newly linked split EGL glue |
| Native legacy control | Existing GLES 3.0 probe passed |
| Bionic dynamic linker / native wire oracle | Direct and split HAL variants passed 15 wire calls, two fork-scoped descriptor lifetimes |
| Browser publish | Release AArch64 WebAssembly build/link passed |
| Actual Chrome WebGPU generated GLES3 | Passed using static diagnostic ELF loader; center red, corner (32,64,128) |
| Actual Chrome legacy EGL/GLES3 window | Existing two-frame GPU-only window smoke exited 0 |
| Vulkan SMP | 4 guest threads / 4 vCPUs; 32 instance and shared-device buffer lifetimes plus abandoned descriptor cleanup passed |

Final generated core image SHA-256:

```text
i386     c48597e0c624c4d8800836bf1c392035730091abe660d424c1545ef5f1c4b628
aarch64  615d1d1a919a00e551dc68e4bc3a512134c7eab9913fa3f99f98eab431f52dbe
```

Native, Bionic, and browser terminal excerpts:

```text
GLES 3.0 probe passed
PASS: Bionic GLES thunk argument/return ABI
PASS: actual Bionic linker, 15 AAPCS64 GLES wire calls, fork-safe descriptor lifetimes
ANGLE (WebGPU, WebGPU, )
OpenGL ES 3.0 (ANGLE 2.1.1 git hash: 3a08fe158c95)
PASS: generated AArch64 GLES3 Bionic/WebGPU draw and presentation
[process exited: 0]
Android GLES3 EGL window submitted 2 GPU-only frames
[process exited: 0]
PASS: 4 concurrent Vulkan threads, 32 instance and buffer lifetimes
PASS: descriptor release with live descendants and stale token rejection
```

Full production Android split-HAL parity, browser dynamic-loader startup,
the pending browser buffer-map integration, and real application workloads
remain acceptance gates. No Vulkan memory/queue/presentation functionality
was added, and no Vulkan data-plane performance claim is made.

## Android branch integration acceptance

Integrated `785aa4a8` and `1937169b` into
`feature/android13-emulator`. The integration worktree also had existing,
uncommitted browser buffer-map, graphics and input work; the two overlapping
files were merged without dropping those edits. This section reports the
combined working-tree validation, not a claim that those pending features
are included in these commits.

- Generator structural/determinism tests: 4/4, existing GLES generation
  check and browser manifest dispatch test passed.
- Native Core: 2452 passed, one pre-existing skip; Native CLI and Wasm R2R
  publish succeeded.
- Android 13 Bionic explicit Vulkan bridge against KosmicKrisp: real Apple
  M5 Max instance/device/buffer probe passed.
- Actual Chromium generated GLES triangle: exit 0, center (255,0,0),
  background (32,64,128), 540x320 screenshot.
- With the pre-existing pending browser mapping work and corresponding
  ANGLE build, raw GLES mapping smoke passed (partial writes, explicit
  flush, 12 MiB upload). A diagnostic extension of the static generated
  GLES probe also passed MapBufferRange/GetBufferPointerv/UnmapBuffer/
  FlushMappedBufferRange and verified read-back before drawing. These
  mapping results are for the combined working tree and do not enable any
  new browser mapping API by themselves.

The default platform glue and Venus paths are still retained, and full
browser Bionic split-HAL startup remains unverified. Integration logs and
screenshots: `/private/tmp/podish-graphics-merge.scwLg0`.

### Browser color readback

The Browser transport now exports ANGLE's actual glReadPixels and stages
the client-memory color output, using the actual pack alignment and, for
GLES3, pack row length and skips. Existing bytes in unused padding/skips
are retained. ANGLE performs the actual GPU readback; the copied result
is not synthesized from draw calls. The pinned WebGPU framebuffer backend
does not implement PBO-destination or depth/stencil readback; the bridge
reports GL_INVALID_OPERATION for those requests instead of silently
returning unchanged or zero bytes. This does not claim new backend
capabilities or change the advertised GLES version.

The normal GLES2 client-array and GLES3 Bionic probes now check real RGBA
output including alignment/row skips, and explicitly check the documented
unsupported pack-buffer result without submitting that unsupported backend
operation. Keep their existing real presentation and fence checks.

`tests/android/generated-gles-shared-image-probe.c` is a normal separate
producer/consumer component test: a GLES2 context renders into one
gralloc-backed GPU surface, waits for its real queue fence, then an
independent GLES3 context samples a cached EGLImage as a real
`samplerExternalOES` into a distinct target. It verifies actual producer
and reader RGBA outputs for two changed frames, and presents the final
reader target through the actual Browser canvas. Build it with the
same static Bionic fixture instructions and set
`GLES_PROBE_EXPECTED='PASS: actual shared EGLImage producer and independent GLES3 external reader'`.
This exercises image sharing across contexts without claiming full
Android SurfaceFlinger layer composition.

The shared-image component also checks a third ordinary RGBA source
frame containing a transparent half and opaque half, sampled with
premultiplied blending over a distinct blue lower layer. Actual
producer transparency and independent reader blue/opaque pixels pass;
this rules out a generic single-context or external-image alpha
failure, not the full Android layer-composition issue.

A separate-process shared-image regression is also provided by
`tests/android/generated-gles-cross-process-image-probe.c`. The
producer renders a real GPU color and waits its actual queue fence;
a normally forked/exec'd independent process inherits its legitimate
graphics file descriptors and opens its own GLES session/context.
It imports and samples the shared EGLImage into a distinct target,
checks actual RGBA and presents to canvas. Actual output
`cross-process-image.log`: reader RGB 37,173,91 alpha 255, PASS.
This tests independent GLES sessions and normal inherited descriptors,
not Binder-specific transfer or full SurfaceFlinger composition.
