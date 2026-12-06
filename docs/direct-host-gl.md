# Direct Host GL: common bridge and presentation plan

Originally based on `feature/android13-emulator` at `e52fd757`; updated
with the approved transport removal at `af5fdb87`. The old guest VirGL
and Venus transport are removed. Host ANGLE remains the default GL
backend; Host Zink is an explicit selection with KosmicKrisp only. This document distinguishes
rendering from presentation.

## Existing boundaries

| Component | Role / decision |
|---|---|
| `graphics/bridge/{abi,gles,elf,generate}.py` | One registry/wire ordering for 250 GLES exports, deterministic compiler-free i386/AArch64 ELF, embedding at build. No second Zink guest library. |
| `AngleDevice*.cs`, `GuestMemory`, `GuestGraphicsStringCache` | Native device translates i386 and AArch64 wire pointers, arrays, buffer maps, GLsync tokens, GL/EGL errors, context/session/share groups and bindings. Now dispatches through `HostGlLibrary` instead of a fixed ANGLE library. |
| `BrowserAngleGles.cs`, ANGLE WebGPU JS | AArch64 64-bit frame and browser GPU resources; shares generated registry and guest string storage. No native Vulkan dependency. Reuse the ABI and validation policy; browser imports are not native EGL pointers. |
| `graphics/guest/{egl,wayland,android-window,gbm}.c` | Keep real guest native window ABI, Wayland proxy and Android dequeue/queue/callback glue. No guest callback passed to native EGL. Move remaining portable EGL bookkeeping to C# incrementally. |
| `scripts/apple/host-zink` | Static Mesa Zink EGL framework accepts a Vulkan resolver and grants an exclusive initialized EGL display lease to C#. No hidden primary context or legacy command/context callbacks. |
| `KmsEglOutput`, Wayland compositor, Android gralloc/HWC | Existing ANGLE texture BO route and independent Vulkan compositor. Converge on shared typed backing and fences as actual native import capabilities are established. |

Native ANGLE implements GLES and uses Metal on Apple, Vulkan on supported
Linux/Windows. Browser ANGLE uses WebGPU. Neither currently exposes a
desktop GL guest personality. Mesa Zink supports desktop GL contexts via
standard native EGL API, but GLES/desktop GL capabilities depend on the
actual Vulkan driver. Do not infer desktop or ES3 capability from a non-null
`eglGetProcAddress`. The direct GLES profile uses actual EGL config
renderable bits, caps the reported GL/GLSL version to the implemented
GLES 2.0/3.0 wire, filters extension strings, and never claims additional
desktop GL entry points. Direct desktop GL is a future registry/profile
extension with its own marshalling and context negotiation.

## Slice 1: native EGL selection, headless real guest rendering

`PODISH_HOST_GL_BACKEND=zink` selects the Apple surfaceless Zink framework
and requires explicit `PODISH_HOST_ZINK_LIBRARY` and
`PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY` (absolute paths to the native
framework executables). Only the real KosmicKrisp ICD is supported;
no system Vulkan loader or other driver is loaded. The latter variable
is deliberately distinct from `PODISH_KOSMICKRISP_LIBRARY` (the explicit
guest Direct Vulkan opt-in): selecting GL must not instantiate the
guest Vulkan ICD. Default/unset backend remains ANGLE with
`PODISH_ANGLE_DIR`. An active process must use one immutable selection
(including Vulkan driver) and compatible native display.

C# owns context/surface creation and actual share relationships. The
native Zink lease just initializes EGL and injects the selected Vulkan
resolver. Direct ICD invocation fills the loader's missing zero-layer
enumeration. Native display leases are exclusive in the same loaded
framework; the resolver stays alive until EGL termination. Slice 1
initially rejected direct Zink presentation rather than switching to CPU
readback; slice 2 adds the shared linear path.

ABI v2 PG_INIT adds optional output pointers for surface and conformance
bits in words 2/3 after the existing renderable output. Existing
ANGLE/WebGPU hosts ignore those words, and new adapters preserve their
old defaults when ignored. Zink requires the new adapter, advertises
pbuffer only in the headless profile and no conformance bits, and rejects
old adapters. Other opcodes and generated ELF images are unchanged. The
new Zink selector always mounts the embedded generated core: no
`PODISH_GENERATED_GLES` opt-in or on-disk GLES core required. The
guest-only EGL adapter still needs the existing build script.

### Reproduce

On an Apple host with built ANGLE and KosmicKrisp:

```sh
export PODISH_HOST_ZINK_DIR="$PWD/artifacts/host-zink"
scripts/apple/prepare-host-zink.sh macosx
graphics/build-generated-glue.sh /tmp/direct-host-glue
dotnet build Podish.Cli -c Release
cli="$PWD/Podish.Cli/bin/Release/net12.0/Podish.Cli.dll"
zig cc -target x86-linux-gnu.2.11 -O2 -Wall -Wextra -Werror \
  -Igraphics/guest/include tests/gles/direct-host.c \
  -L/tmp/direct-host-glue -lEGL -lGLESv2 -ldl -o "$i386_root/probe"

zink="$PODISH_HOST_ZINK_DIR/macosx/PodishHostZink.framework/PodishHostZink"
python3 tests/gles/host-zink-lease.py "$zink" "$kosmickrisp"
PODISH_HOST_GL_BACKEND=zink PODISH_HOST_ZINK_LIBRARY="$zink" \
  PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY="$kosmickrisp" \
  PODISH_GLES_GUEST_DIR=/tmp/direct-host-glue \
  dotnet "$cli" run --rm --gles --rootfs "$i386_root" \
  -e PODISH_EXPECT_RENDERER=zink -e PODISH_EXPECT_PBUFFER_ONLY=1 \
  -e PODISH_EXPECT_ES2_ONLY=1 -- /probe

PODISH_ANGLE_DIR="$angle" PODISH_GLES_GUEST_DIR=/tmp/direct-host-glue \
  PODISH_GENERATED_GLES=1 dotnet "$cli" run --rm --gles \
  --rootfs "$i386_root" -e PODISH_EXPECT_RENDERER=ANGLE -- /probe
```

For the legacy ANGLE control, use `graphics/build-guest.sh` and
omit `PODISH_GENERATED_GLES`. The probe uses the real glibc dynamic
linker, compares dlopen/dlsym and eglGetProcAddress, demands clean GL
error state, renders and asserts one diagnostic pixel, swaps the
pbuffer, and checks sharing and teardown. It is not a window
presentation benchmark. Optional `-e PODISH_TEST_DRAW_COUNT=10000`
times warmed draws and final GPU completion, excluding the readback.

## Next gates and shared-resource dependency

Direct Vulkan Stage7b (independently verified at `69770e36`, merged
into this worktree after the parent accepted it) establishes:

- `ILinearGpuPrimeFile.LinearBacking` / `ILinearGpuBacking` typed
  providers, `SharedGpuPrime.AcquireDirect` exclusive retained
  `SharedGpuPrimeLease` with trusted pointer/size; no guest-supplied
  native address or fd. Validate access, size/alignment and preserve
  ownership until native imports and actual GPU work retire.
- `/dev/podish-gpu` independent allocation and quota accounting,
  `LinearPrimeScanoutBuffer` and actual compositor retirement;
  `VirtualGpuFence` / `VirtualGpuSyncFile` for explicit acquire/release.
  Observing or merging a fence does not grant signal authority.
- The independent Diligent compositor samples the imported linear
  backing without CPU pixel relay. It is now packaged as
  `PodishCompositor.framework`, with no guest graphics protocol.

Both tested Apple drivers support this linear image only for transfer;
do not render into or sample it as a GL texture by assuming EGLImage
interop. For Zink, investigate same-device optimal texture to shared
buffer/image GPU copy using Mesa's Gallium resource/queue ownership.
Existing Zink `resource_from_user_memory` is gated by
`VK_EXT_external_memory_host` and uses HOST_ALLOCATION, not necessarily
the HOST_MAPPED_FOREIGN handle type used by Stage7b. Probe actual native
import, size/alignment and memory requirements; keep GPU writes ordered
through the existing Zink context. Alternatively prove same-device
typed Metal texture import/export using the existing
`vkPodishGetMetalTexture` / `vkPodishImportMetalTexture` helpers, without
turning VirGL-specific handles into a new guest protocol or duplicating
the shared allocation/fence lifecycle. Do not copy frame pixels through
CPU or make a second Zink device solely for presentation.

Ordered milestones (slice 2 implements the first Wayland presentation below):

1. Native direct EGL/GLES selection, real guest loader/draw; verify
   driver limits and explicit unsupported features (this slice).
2. Prove the native GPU transfer into the shared backing on an actual
   Wayland consumer; no new independent allocator. Reuse Stage7b
   ownership, typed descriptors, fence and display target. Consecutive
   frames, resize, three-slot backpressure and retirement pass (slice 2).
   Native ANGLE shared-backing and Android import remain later gates.
3. Reuse the same C# GL device/wire for native AArch64. Expand scalar
   pointer-width/return handling without truncating guest offsets,
   addresses or map/string outputs; share the generated schema,
   syscall frame and owner checks. Actual Bionic dlopen and split HAL
   are gates before Android gralloc/HWC and Wayland can use the common
   backend. Keep native-window/Wayland callbacks guest-side.
4. Extend EGL and desktop GL registry only when selected backend
   actually supplies the API; capability-aware probes and real apps.
   Keep ANGLE WebGPU usable without host Vulkan. Compare zero-CPU
   present performance, GPU context/allocation count and transfer
   overhead against existing compatible paths, then consider defaults.

## Slice 1 acceptance (Apple M5 Max, 2026-12-05)

| Gate | Actual result |
|---|---|
| Build patched Mesa 25.0.7 framework | PASS, macOS; iOS not tested |
| Native i386 Release CLI | PASS, freshly built fibercpu |
| Native Apple managed desktop API build | PASS; not an iOS publish |
| Generated vs legacy ANGLE GLES2 probe | PASS both, actual Metal backend; same test executable |
| Generated vs legacy ANGLE GLES3 probe | PASS both |
| Generated Zink / KosmicKrisp GLES2 | PASS actual glibc loader, GPU shader and VBO draw, errors, shared context, pbuffer-only config, ES3 rejection, no on-disk GLES core |
| Zink / MoltenVK GLES2 | FAIL strict initial context error check: GL_OUT_OF_MEMORY in Mesa framebuffer resize with D24/S8; diagnostic no-depth context worked, not used to misadvertise config |
| Invalid selection and old guest adapter | PASS, unsupported fbdev startup and old adapter initialization explicitly rejected |
| Zink GLES3 | No actual EGL config on either tested driver; not advertised |
| Native lease ownership | PASS exclusive display ownership, native desktop GL 2.1 context, and reacquisition (original test also checked the removed callback lease) |
| Wasm AArch64 publish & actual Chrome/WebGPU generated draw | PASS with baseline native Wasm archive; 540×320 canvas (center red, corner blue (32,64,128)); static ELF fixture loader, not full Android split HAL |
| Compiler-free generation | 9/9 tests, generated wrappers check |
| Real Wayland/Android Zink window, GLES3, guest desktop GL | Pending; not claims of full replacement |

These initial multi-driver results are historical only; current native
Vulkan policy is KosmicKrisp-only. Zink warned that the tested drivers
lacked parts of its base feature requirements (KosmicKrisp: fillModeNonSolid and custom border color;
MoltenVK: logicOp and custom border color). The simple GLES2 draw
passes on KosmicKrisp despite a depth-clip warning; this is not GL
conformance or representative app coverage.

Five independent runs of 10,000 warmed 16×16 triangle draws (one VBO,
final glFinish): median 16.440 ms generated ANGLE, 17.509 ms legacy
ANGLE, 12.841 ms generated Zink/KosmicKrisp. This is only a tiny
headless call/draw microcase, not a comparison of display FPS,
driver feature parity or real app performance.

Logs: `/tmp/host-gl-{cli-i386-final,zink-build,zink-rebuild,native-api,guest-*,zink-lease,browser-publish*,browser-smoke*,bench-*}.log`.


## Slice 2: shared linear GPU Wayland presentation

The selected direction is Stage7b shared backing, not a new texture/fd
protocol. macOS Host Zink/KosmicKrisp can transfer the actual EGL pbuffer
color attachment to the shared backing without ever mapping or reading
frame pixels on the CPU. No second producer Vulkan device, context,
queue, or copy-time intermediate image is created.

- `mesa-linear-copy.patch` exposes a private host-only operation in the
  existing Zink pipe. It checks the **initialized screen's actual**
  `HOST_MAPPED_FOREIGN_MEMORY` transfer-destination buffer capability and
  import alignment without making a probe GL context. Import only
  validated, aligned, coherent backing storage; require compatible
  memory requirements and actual pointer memory types. The native
  importer is a VkBuffer and imported VkDeviceMemory alias, not a new
  allocation of pixel pages.
- On swap, the native operation uses the EGL **window-system draw
  framebuffer**, not the currently bound guest FBO. Mesa flushes GL
  state, Zink's ordered command batch records its normal image layout
  barrier, `vkCmdCopyImageToBuffer`, and the transfer-write visibility
  barrier. The real batch fence gates completion. No GL bindings are
  changed. XRGB8888 and top-first row orientation were verified on the
  actual selected driver. Unsupported formats/imports/waits return
  failure, never CPU readback.
- `AngleDevice.LinearWayland.cs` owns the pinned typed LinuxFile, exclusive
  `SharedGpuPrimeLease`, native handles and virtual acquire sync-file. At
  most three persistent imports per surface, at a fixed pitch, are
  reused on repeated swaps. Resize/destruction retires the native
  importer before releasing its lease; any compositor reference retains
  the shared allocation independently. A driver wait which cannot prove
  completion must keep the import/mapping and driver retained until
  process exit, rather than unmap pages that could still be in use.
- Guest `graphics/guest/wayland.c` uses the existing libwayland callback
  adapter. It allocates the slots with `/dev/podish-gpu`, makes ordinary
  linear dma-buf buffers, sends the actual acquire sync-file through
  `zwp_linux_explicit_synchronization_v1`, and waits for the existing
  `wl_buffer.release` to reuse each slot. No separate GL allocator,
  compositor, HWC protocol, or guest pointer to native GL. The same
  C# device handles existing ANGLE dispatch. The existing Vulkan
  compositor imports the shared memory as a storage buffer and samples
  it on the GPU.
- The later shared epoch API (parent `89ca3300`) closes the producer/
  consumer race independently of guest release events. Native GL now
  participates via `AcquireDirect(file, size, alignment)` (mandatory participation).
  Each swap reserves a write, waits for existing actual GPU readers
  outside the EGL/display lock using the asynchronous ioctl path, then
  revalidates the exact owner, binding, surface and native import.
  `TryBegin` precedes any backing write; `Publish` follows actual GPU
  completion and successful EGL swap. Timeout, task retirement and
  surface teardown cancel pending reservations. A failed copy retires
  the native import before abandoning the active write, or quarantines
  the import and epoch together on unproven GPU retirement. No separate
  GL-specific backing or reader arbitration. Ordinary guest buffer
  release still controls the guest adapter's slot selection. As with
  the shared Vulkan contract, arbitrary guest CPU mmap writes are
  outside GPU epoch arbitration.

ABI v2 PG_INIT word 4 is an additional optional output indicating the
linear presentation profile. Old hosts ignore it and new guest adapters
default to the old behavior. Direct Zink Wayland requires the new
adapter. The host advertises a window config only with the independent
backing + Vulkan compositor path and a real driver capability query;
the guest adapter narrows that window bit to the Wayland platform.
In this profile PG_PRESENT_WAYLAND_GPU returns the observational
acquire fence fd rather than the legacy success value 0. All other GLES
core ordinals and thunk images remain unchanged. Neither host PG_FRAME
nor guest shm fallback is allowed for a direct Zink surface.

### Reproduce slice 2

Prepare the same framework, CLI and generated glue as slice 1. Use a
Debian i386 glibc root filesystem with `libwayland-client0`,
`libwayland-egl1` and `libwayland-dev`. Install `weston` and
`libwayland-cursor0` for the optional unmodified app smoke.

```sh
python3 tests/gles/host-gl-linear.py "$zink" "$kosmickrisp"
PODISH_GLES_WESTON=1 tests/gles/run-direct-wayland.sh     "$cli" "$i386_root" "$zink" "$kosmickrisp" "$compositor"
```

The runner enables `PODISH_SHARED_GPU=1`. It does not enable the guest
Direct Vulkan ICD. Build the standalone Diligent compositor with
`scripts/apple/prepare-compositor.sh` and pass its
`PodishCompositor.framework/PodishCompositor` executable with
`--compositor`. The `PODISH_HOST_GL_BACKEND=zink` window route requires
this compositor; fbdev/KMS native window targets are still rejected.
Native ANGLE and Wasm ANGLE defaults are unchanged.

### Slice 2 acceptance (Apple M5 Max, 2026-12-05)

| Gate | Actual result |
|---|---|
| Native Zink capability + GPU copy probe | PASS: actual 16 KiB import alignment, invalid alignment/stride rejected, two GPU color patterns and row order, retained import, default draw-buffer picked even when a different user FBO is bound |
| Real i386 glibc / libwayland / EGL probe | PASS: 8 transfers, 8 GPU compositions, 64x64 then 96x64, invalid non-typed fd and pitch rejected, 6 persistent imports created/retired across both sizes |
| Unmodified Debian Weston 10.0.1 `weston-simple-egl` GLES2 | PASS: 3s bounded run, 1196 GPU transfers/compositions, 3 persistent 250x250 imports all retired, 1057 output-present events; no GL-frame CPU relay |
| Native Zink headless + native desktop GL lease | PASS, real GLES2 draw and actual GL 2.1 context, exclusive lease reacquisition |
| Native ANGLE generated/legacy GLES3 | PASS both |
| Existing ANGLE Wayland path | Guest loader and 8 GPU submissions PASS, compositor import FAIL (8 warnings); reproduced identically on pre-slice-2 commit `d5a1e48a` using same ANGLE framework. Not a presentation pass or useful FPS comparison. |
| AArch64 native Stage7b Vulkan regression / KosmicKrisp | PASS: quota and VMA ownership, typed PRIME, fence merge/authority, independent allocation, duplicate producer rejection, GPU red/green transfer |
| Compiler-free GLES generation / WebGPU manifest | PASS 9/9 and manifest check |
| Wasm AArch64 published smoke | PASS actual Chrome/WebGPU 540x320 image, center red and corner (32,64,128); reused baseline native Wasm archive |
| AArch64 split guest adapter build / real Bionic wire oracle | PASS, new Android adapter builds with NDK; actual Bionic linker, 15 AAPCS64 argument/return calls, fork-safe descriptor lifetimes (wire oracle, not actual Native GLES backend) |
| Native AArch64 GLES / production Android EGL/HWC, ANGLE shared backing, iOS | Not yet implemented/verified |

The stock-app counts are actual log events for the bounded run, not
display refresh rate (multiple commits can be composed per output
presentation). GPU copy is synchronous in this slice; asynchronous
queue/fence pipelining is a later performance optimization, not required
to achieve the no-CPU-pixel-relay path. There is one GPU frame copy
into the shared backing, not zero-copy rendering into it.

Acceptance logs: `/tmp/host-gl-final-accept2/{probe,probe-engine,weston,weston-engine}.log`,
`/tmp/host-gl-linear-{native-final,headless,lease-final,vk-regression,angle-generated,angle-legacy,browser-smoke}.log`,
`/tmp/host-gl-{base-angle-wayland,angle-wayland-regression}-engine.log`.


## Slice 2b: actual shared write/reader epochs

Updated the independent Host GL worktree with accepted common layer
`89ca3300`. The existing generated GLES ABI and native Zink copy are
unchanged. Only PG_PRESENT_WAYLAND_GPU on a participating native linear
surface can suspend; all other GLES ioctls retain the ready synchronous
path. The frame is captured once and the result written only after the
reservation resumes. An acquire descriptor that cannot be copied back
is closed. See [the shared lifecycle contract](shared-gpu-epochs.md).

Run the real Wayland test with `PODISH_GLES_EPOCH_TESTS=1` in addition
to the slice-2 runner options. The extra tests intentionally use the
already imported first slot without waiting for the guest's ordinary
release event. They use the real compositor, not a fake consumer:

- `wait`: a separate guest thread detaches the surface after 200 ms.
  The raw graphics ioctl waits while the compositor retains the reader,
  then the same slot's GPU copy completes only after the detach and
  actual retirement. One imported slot, two GPU transfers, one GPU
  composition, normal destruction.
- `cancel`: leave the reader retained for the bounded 10 s wait.
  The request returns EGL_BAD_ACCESS without GPU copying. Re-reserve
  the same native import, detach from another guest thread, and
  complete after actual retirement. One import, exactly two transfers
  and one composition; canceled request did not write or publish.

Normal eight-frame/resize probe and stock Weston still pass (1177
GPU transfers/compositions in the bounded 3 s run, three native imports
all retired). Native generated and legacy ANGLE GLES3, native Zink
headless GLES2, shared epoch unit tests (4/4), and actual Chrome
WebGPU generated GLES3 draw also pass (center red, blue corner at
540x320). No CPU pixel fallback. Logs:
`/tmp/host-gl-epochs-normal/{probe,probe-engine,weston,weston-engine}.log`
and `/tmp/host-gl-epochs-final/epoch-{wait,cancel}{,-engine}.log`,
`/tmp/host-gl-epochs-{angle-generated,angle-legacy,headless,core,browser-smoke}.log`.

## Slice 2c: independent compositor, mandatory epochs, no transport

Merged the accepted removal group at `af5fdb87` into this worktree.
Direct Zink retains its surfaceless native EGL display, real Vulkan
resolver, GPU copy/import entry points and native texture export.
The old private context creation/current/share-group callbacks are
removed from the native bridge and framework exports; C# owns EGL
objects using standard EGL. The native display lease test now creates
a desktop GL 2.1 context directly via standard EGL (host capability
only, not a new guest GL API).

The GL-only CLI uses the independent compositor and shared allocator
request flag, not a guest protocol selection. The adapter's ordinary
Wayland buffer release is awaited before invoking the swap ioctl; the
host then independently gates writing on actual GPU reader retirement.
There is no explicit incoming guest retire fence argument in this GL
ABI. When adding Android native-window acquire fences, wait for that
dependency before reserving a write, as specified by the common
lifecycle contract, so delayed legitimate Wayland commits are not
locked out. Native import teardown and write publication remain the
same.

Actual acceptance against the standalone KosmicKrisp and
PodishCompositor frameworks on Apple M5 Max:

| Gate | Result |
|---|---|
| Rebuilt native Host Zink, exported symbols | PASS; only direct lease, typed native copy/import and texture export helpers remain, along with standard EGL |
| Native display lease / GPU copy diagnostics | PASS: native desktop GL 2.1 via EGL, exclusive reacquisition, real GPU pixel/orientation and FBO preservation |
| GL-only i386 guest Wayland | PASS: allocator node present; removed transport nodes and unrelated direct Vulkan node absent, 8 transfers / 8 compositions, 6 imports retired across resize |
| Real native consumer epoch wait / cancel | PASS both, two transfers / one composition per test; canceled reservation did not copy; one import retired |
| Unmodified Weston GLES2 | PASS: 1165 transfers / compositions in bounded 3s run, 3 persistent imports retired (another run: 1193) |
| Native headless | PASS Zink GLES2, generated and legacy ANGLE GLES3 |
| Native API and CLI builds | PASS, macOS managed builds |
| Shared epoch unit tests / generated ELF | PASS 4/4 and 9/9; wrapper generation check |
| Browser AArch64 | PASS publish and actual Chrome/WebGPU guest draw, center red and blue corner in 540×320 canvas, baseline native Wasm archive |

Logs: `/tmp/host-gl-no-transport-final/`, `/tmp/host-gl-no-transport-*.log`.
Native ANGLE shared linear Wayland, Native AArch64 GLES, Android
EGL/gralloc/HWC presentation and iOS remain unverified. The native
Apple desktop app's Vulkan compositor profile still disables guest GL;
the verified window route here is CLI Wayland, not that app package.

## Slice 3: native ANGLE/Metal joins the same linear presentation path

The macOS ANGLE source variant now provides the same four trusted
native operations as Zink: alignment query, import, copy and retire.
It uses the current EGL **draw** pbuffer even when the EGL read surface
or guest's bound GL framebuffer differs. It does not call guest GL
functions, create internal guest-visible GL objects, consume a pending
GL error, use a separate GL context/device/queue, or read frame pixels
on the CPU.

Why a small native ANGLE extension rather than a GL blit through the
guest context: the stock macOS framework's Metal device and texture
client-buffer extensions can import a buffer-backed Metal texture.
An actual native probe rendered into that texture using GL blit, but
the result was bottom-first and the ES2 ANGLE blit extension disallows
flips. A GL blit workaround would also need internal FBO/texture names
and guest GL state management. The native extension accesses the
existing offscreen draw texture instead and changes no GL bindings.

- `scripts/apple/host-angle/linear-copy.mm` uses the **initialized
  ANGLE Metal device** (unified memory required). It imports the
  retained typed backing via `newBufferWithBytesNoCopy`, checks
  page alignment, exact pointer aliasing and size, and caches one
  Metal buffer per slot. One compute pipeline is shared across slots
  and resize; the pipeline cache is reset at native display teardown.
- The operation ends/submits ANGLE's current batch and submits one
  compute pass on the **same existing Metal command queue**. It writes
  XRGB8888 with top-first orientation directly into the imported
  pages, accepting the actual RGBA8/BGRA8 draw texture and pitch.
  No intermediate image is allocated. The copy is synchronous and
  checks actual Metal command completion and ANGLE completion errors.
  Unknown retirement quarantines the import, backing and write epoch.
- `HostGlLibrary` binds these private exports from the selected backend;
  `AngleDevice.LinearWayland.cs`, slot imports, virtual sync-files,
  mandatory writer/reader epochs, Wayland platform glue, and Vulkan
  compositor are unchanged. The generated guest library/ABI is
  identical for both backends. There is no new transport. The raw
  CPU-frame ioctl is rejected for a linear Wayland surface.
- An explicit independent Vulkan compositor with `--gles` requires
  a capable native GL backend. Unmodified ANGLE still supports its
  previous headless and ordinary ANGLE/KMS profile, but is rejected
  for the shared linear route rather than silently reading CPU pixels.
  ANGLE WebGPU in Wasm is unaffected and requires no native Vulkan
  or macOS extension.

### Reproduce

Use a dedicated, writable, dependency-synced standalone ANGLE checkout
at `3a08fe158c95b95504fc913b3f499951adf1f92a` (same upstream revision
as the browser source variant, without its unrelated WebGPU patches).
The builder applies the small GN integration patch and copies the
native operation into libGLESv2. It enables ANGLE Metal only and uses
upstream's runtime internal-shader compilation path so the optional
Xcode Metal compiler component is not required. Existing GN/Chromium
dependencies, Xcode and ninja are prerequisites. This is a macOS
arm64 CLI build, not yet an XCFramework/iOS package.

```sh
scripts/apple/prepare-host-angle-linear.sh "$angle_checkout"
angle="$angle_checkout/out/podish-metal"
python3 tests/gles/host-gl-linear.py --angle "$angle"
PODISH_GLES_VERSION=3 PODISH_GLES_EPOCH_TESTS=1 PODISH_GLES_WESTON=1 \
  tests/gles/run-direct-wayland.sh "$cli" "$i386_root" "$angle" - "$compositor"
```

The same runner accepts `"$zink" "$kosmickrisp"` in place of
`"$angle" -` for Host Zink GLES2; both use the exact same generated
guest binary and compositor. `PODISH_GLES_VERSION=3` additionally
checks the negotiated ES3 version and actual vertex-array API.

### Acceptance (Apple M5 Max)

| Gate | Result |
|---|---|
| Native ANGLE source build | PASS from a clean pinned source (only this native patch); repeated build script succeeds |
| Shared native color probe | PASS ANGLE and Zink: real imported pages, two color patterns, row order, alignment/stride rejection, different bound FBO and EGL read surface, pending GL error preserved |
| Native ANGLE GLES2 Wayland | PASS: 8 frames including resize, 6 persistent imports retired, both actual epoch wait/cancel tests |
| Native ANGLE GLES3 Wayland | PASS: negotiated ES3/VAO calls, 8 GPU transfers/compositions, 6 imports retired |
| Stock Weston GLES2 (ANGLE) | PASS: 1178 transfers/compositions in bounded 3s run, 3 imports retired (repeat: 1186) |
| Stock Weston GLES2 (Zink regression, same runner/compositor) | PASS: 1144 transfers/compositions in bounded 3s run, 3 imports retired; 8-frame probe and both epoch tests also pass |
| Native ANGLE headless regression | PASS generated ES3 on patched and stock ANGLE, legacy GLES control on stock ANGLE |
| Unpatched ANGLE + explicit Vulkan compositor | PASS explicit startup rejection without shader/copy extension, no CPU fallback |
| WebGPU browser | PASS published AArch64 generated GLES3 probe on real Chrome, 540x320 center red and corner (32,64,128), reused baseline Wasm native archive |
| Core epoch / generator tests, native managed API build | PASS 4/4, 9/9 and build |

The Weston counts are work submitted/composited within a bounded
smoke, not display FPS or a statistically sound performance ranking.
The original ANGLE texture-import route failed to present on this
fixture; this is the first verified Native ANGLE shared backing route.
Native AArch64 GLES frame/argument handling and Android native-window/
gralloc/HWC integration remain the next common-path milestone. The
Apple desktop app packaging/selection, iOS and non-Apple native
backends are not claimed here.

Logs: `/tmp/host-angle-shared-wayland{,-final,-frame-reject}/`,
`/tmp/host-zink-shared-wayland-{regression,frame-reject}/`,
`/tmp/host-angle-linear-*.log`.

## Slice 3b: KosmicKrisp-only native Vulkan policy

Integrated the approved parent update `8be2f310`. Host Zink and the
native guest Direct Vulkan bridge now call the same `KosmicKrispHost.Load`
implementation. It requires Apple ARM64 and an absolute path, resolves
`vk_icdGetInstanceProcAddr` directly (never the system loader), queries
all physical devices in a temporary Vulkan 1.2 instance and accepts only
`VK_DRIVER_ID_MESA_KOSMICKRISP` (28). The identity instance is destroyed
before GL or guest device initialization; no temporary VkDevice or
GPU queue is created. The shared check is compiled for i386 GL builds
too, independently of whether the guest Direct Vulkan device is built.

Use `PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY` for the Host Zink
producer, while `PODISH_KOSMICKRISP_LIBRARY` remains the separate
explicit guest Direct Vulkan opt-in. This avoids implicitly mounting
the guest Vulkan ICD when choosing GL. Both can deliberately point at
the same packaged native ICD. The previous generic driver variables
are no longer used. Native ANGLE and Wasm WebGPU are unchanged.

Selection verification:

```sh
tests/gles/run-zink-selection.sh "$cli" "$i386_root" "$zink" "$kosmickrisp"
# Optional fifth argument: an installed unsupported ICD, for negative testing only.
```

Actual acceptance on Apple M5 Max:
- Native i386 Zink headless GLES2 loader/draw/GL error/share-group pass.
  Relative and missing paths, and an actual installed non-KosmicKrisp
  ICD, fail before guest startup.
- Zink shared Wayland 8 transfers/compositions with resize, both real
  consumer retirement wait and cancellation tests pass. Stock Weston
  1166 transfers/compositions in bounded 3s, three imports retired.
- AArch64 Bionic Direct Vulkan native-buffer probe and actual rejection
  of a relative path and non-KosmicKrisp ICD pass using the shared
  loader. Real GPU transfer of 1024 pixels red then green, pending
  acquire/fence ordering, allocation and typed epoch ownership pass.
- Native ANGLE GLES3 shared Wayland: 8 transfers/compositions, resize
  and all 6 imports retired. Actual Chrome/WebGPU GLES3 probe: same
  540x320 red-center/blue-corner image. Shared epoch tests 4/4,
  generated ELF tests 9/9, both native CLI architectures build.

Logs: `/tmp/host-gl-kk-only-*.log`,
`/tmp/host-gl-kk-only-{zink,angle}-wayland/`.

## Slice 4: Native AArch64 GLES, real Bionic loader

The native C# dispatcher now consumes both existing generated frame
formats. It does **not** generate a second GL dispatcher or use browser
interop for native AArch64.

- Guest architecture determines the allowed request: 32-bit
  `0xc0305047` (plus the existing i386 legacy request), or 64-bit
  `0xc0605047`. Only the negotiated frame is captured once. Native ioctl
  result writes use the same guest word width (signed result extended
  to 64 bits for AArch64), including async presentation replies.
- `GlesArgs` makes the distinction between 32-bit scalars, pointer-width
  values, signed `GLintptr/GLsizeiptr`, and opaque GLsync tokens explicit.
  A nonzero upper word of a scalar is rejected, not truncated. GLSL floats
  and the two halves of GLuint64 keep the established ABI. The one
  compiler-independent declaration registry still produces the same
  250 guest symbols for i386 and AArch64.
- `GuestMemory` validates actual guest virtual ranges, reads pointer
  arrays at the guest width, and writes full-width pointer outputs.
  Shader arrays, client vertices/indices, VBO/PBO offsets, mapping and
  string staging and outputs, EGL negotiation, and sync-token lookup
  share these helpers. Unbounded transfers are rejected before narrowing
  a size; buffer allocations exceeding the existing signed-32-bit
  allocation range are explicitly reported as GL_OUT_OF_MEMORY rather
  than allocating a truncated-sized buffer. No native GL pointer is
  returned to the guest.
- The loader selects the actual initial guest architecture before
  mounting the corresponding embedded ELF, prior to running guest
  instructions. AArch64 uses
  `/run/podish-gles-generated/libGLES_podish_thunks.so`; a regular
  placeholder at its Android vendor dependency path is overmounted
  read-only with the same embedded ELF. The i386 EGL/GBM adapter path
  is unchanged. Built-in AArch64 GBM adapter is not implemented.
- `graphics/build-android-generated-glue.sh` compiles the same guest
  EGL/ANativeWindow/Wayland adapter with NDK API 33 and an explicit
  native SONAME `libGLES_podish_host.so`. The existing WebGPU split
  builder uses this common script with its original SONAME and
  gralloc build. Native headless AArch64 negotiates pbuffer only;
  Android native-buffer and no-config window extensions are not
  advertised before the corresponding path is implemented. Existing
  browser profile defaults remain intact.

The expanded probe exposed a real Mesa 25.0.7 GLES2 GLThread issue:
uploaded client arrays use a base-instance command absent from the
GLES2 dispatch table, returning GL_INVALID_OPERATION on an otherwise
valid draw. Disabling GLThread in a diagnostic proved the same client
data rendered correctly. `mesa-gles2-glthread.patch` restricts this
native Mesa framework's GLES2 contexts to the ordinary synchronous
GL frontend (even if a host GLThread override requests enablement).
It does not change Gallium/Vulkan queue submission, add staging GL
objects in the guest namespace, or introduce frame-pixel readback.
The valid client array upload remains the driver's responsibility.

### Reproduce

```sh
graphics/build-android-generated-glue.sh "$ndk" "$mesa_source" /tmp/a64-glue
dotnet build Podish.Cli -c Release -p:FiberGuestI386=false -p:FiberGuestAArch64=true
PODISH_HOST_GL_BACKEND=angle PODISH_ANGLE_DIR="$angle" \
  tests/gles/run-aarch64-headless.sh "$cli" "$android_root" "$ndk_clang" /tmp/a64-glue
PODISH_HOST_GL_BACKEND=zink PODISH_HOST_ZINK_LIBRARY="$zink" \
  PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY="$kosmickrisp" \
  tests/gles/run-aarch64-headless.sh "$cli" "$android_root" "$ndk_clang" /tmp/a64-glue
```

The runner builds actual API 33 Bionic applications with the split EGL
adapter as a dependency. It installs only the adapter and an empty core
placeholder in a private minimal root containing the real Android 13
dynamic linker and libraries; successful loading therefore exercises
the embedded host-provided ELF, not the on-disk build-time copy.

### Acceptance (Apple M5 Max)

| Gate | Actual result |
|---|---|
| AArch64 Bionic / native ANGLE GLES2 | PASS real shader/VBO and client array draws, errors, pbuffer, shared objects and separate guest pthread contexts/surfaces |
| AArch64 Bionic / native Zink KosmicKrisp GLES2 | PASS same probe, including client indices, explicit non-ES3 capability, real GL errors; repeat with Mesa GLThread enable override PASS |
| AArch64 native ANGLE GLES3 | PASS actual VAO, 3D textures, pixel-store/PBO, uniform vectors/arrays, buffer mapping/flush, sync and share-group API |
| High address and wide signed arguments | PASS actual mmap above 4 GiB: ioctl frame, shader pointer/length arrays, GL input/output and cached string output; full VBO offset round trip, high mapping output destination, invalid large sizes/offsets and forged high sync token rejected without alias |
| IA-32 generated and legacy ANGLE GLES3 | PASS |
| IA-32 native ANGLE/Zink shared Wayland | PASS 8 frames/resize, both reader wait/cancel tests, cached import retirement; stock Weston 1186 / 1168 transfers/compositions respectively in bounded 3-second run |
| Native driver selection | PASS KosmicKrisp-only Zink and actual alternate-ICD rejection |
| AArch64 guest Direct Vulkan native-buffer regression | PASS typed allocation, pending acquire/fence/epoch and 1024 real GPU pixels red then green |
| Browser split guest adapter | PASS shared builder, real Bionic wire oracle 15 calls and fork-safe descriptor cache |
| Actual browser GLES3/WebGPU | PASS published Chrome probe 540x320, red center and (32,64,128) corner |
| Common argument/epoch tests and generated ELF | PASS 7/7 and 9/9, generated source check |

The Weston numbers are smoke work counts, not FPS measurements or a
formal performance ranking. Zink remains GLES2-only on this native
driver, and its known Mesa feature warnings remain.

**Remaining Android milestones:** complete native PGR1 gralloc
buffer/window binding with actual acquire/release fences, negotiate
the real Android pixel format and stride for the shared GPU copy,
then import and sample gralloc EGLImages for SurfaceFlinger through
the same backing/reader epoch mechanism. A headless Bionic adapter
does not prove stock Android HAL loading, SurfaceFlinger or HWC
presentation. No Android image/window capability is claimed yet.
Native AArch64 Linux distro Wayland adapters and iOS packaging also
remain unverified. Do not replace the browser Android profile or
introduce CPU frame relays to work around any of these gates.

Logs: `/tmp/host-gl-a64-{angle,zink,zink-glthread}-final.log`,
`/tmp/host-gl-a64-regression-{angle,zink}-wayland/`,
`/tmp/host-gl-a64-*.log`.

## Slice 5: native Android producer-only PGR1 window

With shared GPU enabled and the independent Wayland compositor selected,
the native AArch64 EGL adapter negotiates a separate producer-window bit
and actual native visual ID (BGRA8888 = 5 in this slice; see slice 7 for preferred
RGBA). Older native libraries retain
their previous Wayland-only or pbuffer profile. The Browser ANGLE/WebGPU
Android profile is unchanged. The window capability does **not** imply
native-buffer EGLImage import, no-config contexts, or native fence
extensions. Those remain unadvertised in this profile.

The guest-only ANativeWindow adapter invokes the actual guest callbacks,
requests HW_RENDER/HW_TEXTURE and its negotiated format, dequeues and
waits the real guest retire fence before binding. The host pins the
typed PGR1 descriptor using the shared Pgr1Layout parser, checks the canonical 256-byte row pitch, zero
offset, 4Bpp native visual, exact host-page allocation and bounds, and
resizes the same native EGL pbuffer when needed. The swap shares the
existing Wayland GPU import/write epoch/retirement implementation;
the slot cache retains three native imports (with retirement on slot
replacement). A GPU-completed publication returns a virtual sync-file fd
to the guest queueBuffer callback. The guest transfers ownership of that
fd, not a host pointer or native fd. Both GL and Vulkan producers continue
to use the shared backing device, leases, epochs, and compositor.

Native ANGLE's existing Metal compute copy now preserves alpha for BGRA
Android buffers (XRGB for Wayland remains opaque). Zink queries the
actual surfaceless EGL pbuffer configuration and only negotiates BGRA
when its actual Vulkan image has matching BGRA order. The native copy
rejects inconsistent requested formats before writing. No RGBA/RGBX
producer format support is implied by the shared PGR1 allocator's support.

### Reproduction and acceptance

```sh
graphics/build-android-generated-glue.sh "$ndk" "$mesa_source" /tmp/a64-glue
android/build-gralloc-hal.sh "$ndk" "$mesa_source" /tmp/pgr1-gralloc
PODISH_HOST_GL_BACKEND=angle PODISH_ANGLE_DIR="$angle" \
  tests/gles/run-android-window.sh "$cli" "$android_root" "$ndk_clang" \
    "$mesa_source" /tmp/a64-glue "$compositor" /tmp/angle-window.log /tmp/pgr1-gralloc/gralloc.podish.so
PODISH_HOST_GL_BACKEND=zink PODISH_HOST_ZINK_LIBRARY="$zink" \
  PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY="$kosmickrisp" \
  tests/gles/run-android-window.sh "$cli" "$android_root" "$ndk_clang" \
    "$mesa_source" /tmp/a64-glue "$compositor" /tmp/zink-window.log /tmp/pgr1-gralloc/gralloc.podish.so
```

Test-only callbacks use the real backend-neutral gralloc HAL to allocate
PGR1 handles (97x63, 512-byte pitch, 32768-byte size on M5 Max). The fixture
confirms there is no guest Vulkan device or loader. The same
production HWC Wayland client submits those allocations and fences;
the independent native GPU compositor consumes them. The fixture uses
the real Bionic loader and embedded generated GLES core with an empty
vendor placeholder. It is **not** stock Android BufferQueue and does not prove
SurfaceFlinger composing imported EGLImages.

| Gate | Apple M5 Max result |
|---|---|
| Native angle / zink GPU BGRA copy | PASS exact RGBA color and alpha bytes, unsupported copy order rejected, no GL state/error loss |
| Real Bionic ANativeWindow producer | PASS both backends 8/8 transfers + 8/8 GPU compositions, 3/3 cached imports retired, PGR1 padded allocation, real producer/retire fence, malformed layout and non-typed fd rejection, cancel on teardown |
| AArch64 headless regression | PASS both GLES2, ANGLE GLES3 |
| i386 Wayland regression | PASS both 8-frame/resize, shared epoch wait & cancel, stock Weston 1160 / 1195 transfers and compositions (bounded smoke counts, not comparative FPS) |
| Browser regression | PASS shared split adapter real Bionic wire oracle, published Chromium actual WebGPU generated GLES3 (540x320, red center and (32,64,128) corner) |

Logs: `/tmp/host-gl-{angle,zink}-android-{window,probe,headless}.log`,
`/tmp/host-gl-android-regression-{angle,zink}/`,
`/tmp/host-gl-android-browser-smoke.log`.

After merging the common gralloc/Vulkan migration, both backends pass
again with the real gralloc HAL and shared C# metadata parser. Next:
validate stock BufferQueue and implement a shared EGLImage consumer lifecycle. A producer must not
be blocked for the full lifetime of a cached Android EGLImage;
reader admission and real GPU retirement must be per publication/use.

## Slice 6 (native reader capability probe)

The approved next design uses a shared C# reader lifetime and publication
ticket; the native sampling implementations need not be identical:

- ANGLE Metal: import the existing coherent pages with
  `newBufferWithBytesNoCopy`, create a same-storage linear MTLTexture
  (BGRA/RGBA), and hand it to the actual
  `EGL_ANGLE_metal_texture_client_buffer` implementation. Do not keep a
  reader epoch merely because an EGLImage or texture binding remains
  cached. A native alias may be sampled only while its publication is
  held through actual GL queue retirement.
- Zink: import the same backing as a HOST_MAPPED_FOREIGN transfer-source
  VkBuffer and use the existing Gallium/Zink queue to copy to a
  reusable optimal GL texture. Retire the read epoch after actual copy
  completion; cache the copied publication, not a separate image per
  draw/texture sibling. The native copy validates source and destination
  byte order and format, and does not use CPU pixel staging.

`tests/gles/host-gl-reader.py` is a host-only capability test before
enabling a guest extension. On Apple M5 Max it passes for **both**
backends: actual EGL pbuffer producer GPU writes two different BGRA
publications with padded 97x63/512-byte rows; the first is red with
half alpha and second is green. Actual GLES2 shader sampling through
two EGLImage texture siblings returns the expected RGBA pixel for
each publication. The ANGLE mapping is never copied; Zink uses one
GPU copy per publication and the second sibling sees the same
optimal texture storage. Diagnostic pixel readback is not part of
the display path. Both native drivers report no native
`GL_OES_EGL_image_external` in this configuration, so the capability
test uses real `GL_TEXTURE_2D`, not a fake external texture extension.
Guest external-texture lowering, reader epoch wiring, RGBX semantics
and the stock Android RenderEngine are separate acceptance gates.

### Guest reader integration

The native backend capability check enables the reader. It requires the rebuilt native capability entry
points, the shared presentation profile, and an AArch64 GLES2
context (slice 7 also supports ESSL1 external shaders in ANGLE GLES3). Backends without those native capabilities do not advertise
image extensions. The reader supports the restricted
external-image shader lowering already used by the managed GLES bridge;
it is not a full EGLImage/renderbuffer or external ESSL3 implementation.

The GLES2 native window's RGBA8 format also needs the
`GL_OES_rgb8_rgba8` capability for Android 13 Skia to wrap it as a
renderable backend surface. Report this existing format capability
only if the current native driver reports it, through the same
filtered joined/indexed extension list and count. Do not expose
unimplemented native extension entry points. The actual Bionic writer
probe creates both RGBA8_OES and RGB8_OES renderbuffers, clears and
reads their pixels, then checks the extension. Both ANGLE and Zink
pass; the previous bridge passed the pixel checks but hid the
capability. The GLES3 native window test also checks indexed and joined
extensions agree. In the full Android 13 ANGLE admission retry,
FallbackHome no longer suffered its previous null SkSurface crash;
the real Shattered Pixel Dungeon activity reached resumed, focused,
reported drawn and its actual ANGLE ES2 context. Subsequent
eglSwapBuffers returned EGL_BAD_ACCESS, however: the captured host
window was black and game graphics remain unvalidated.

The next diagnosis traced that error to ANGLE's native
`podish_angle_submit_draw_linear` returning -1. An untouched pbuffer
does not yet have a Metal color texture: ANGLE allocates the default
attachment only when it is used. A legal initial swap can happen
before any default draw while the app uses a private FBO. The native
copy now obtains the actual default attachment and initializes only
new, undefined storage on the same ANGLE GPU queue before copying;
the existing rendered attachment and user FBO are not modified. The
host regression exercises both an untouched pbuffer and one with a
private FBO bound, verifies actual zeroed RGBA backing, the private
FBO's original magenta pixels, preserved GL binding and pending
error, and the existing colored frame and orientation checks.
The old ANGLE copy failed on the untouched pbuffer; Zink and the
repaired ANGLE both pass. This is a native presentation fix, not proof
that the game's own first frame has been produced.

The host uses the common `Pgr1Layout.TryParse` against a guest-MMU
snapshot, resolves a typed shared backing and caches one native
image per backing/layout in the owning session. Independent public
EGLImage tokens and texture siblings share this cache. Private
texture names are not guest bind/attachment targets; the guest-visible
texture namespace, parameters, shader lookup, and native GL error
semantics are preserved by C#. EGLImage destruction does not destroy
live texture siblings. A deleted name retained by another shared context
keeps the backing alive. Native import teardown requires real retirement;
a failed native wait quarantines the exact reader and backing.

For each external-image sampling batch, the shared `SnapshotPublished` /
`TryRead` contract admits the current publication. ANGLE Metal keeps that
reader through `finishCommandBuffer` (initial conservative synchronous
draw batch). It never copies the image. Zink refreshes its reusable
optimal texture only on a new publication, then releases the reader
after the existing native queue has completed the transfer. Additional
texture siblings and draws reuse the same optimal storage. RGBA/RGBX/BGRA
reader formats are checked against actual native capability and exact
native image format; RGBX uses opaque alpha, not the fourth input byte.
Host-only RGBA/RGBX format fixtures sample real native pixels; slice 7
extends the end-to-end guest probe to actual GPU-produced RGBA.

Run the slice 5 command with host `PODISH_TEST_READER=1`. The test
creates actual gralloc buffers, real Bionic EGLImage handles and
external texture siblings with separate public image tokens; samples
each actual GPU publication in two shared contexts, destroys image
tokens before sampling, and destroys a texture name while another
context still has its sibling bound. Both native drivers pass eight
GPU publications, sixteen exact pixel samples plus the retained
shared-context sample, and eight actual HWC Wayland compositions.
Zink logs exactly eight native image refreshes; ANGLE logs none.
Targeted shared epoch/PGR1/external shader/Vulkan capability tests:
37/37.

The first real Android service graph diagnostic using the stock Android
EGL loader successfully loaded `/vendor/lib64/egl/libGLES_podish_host.so`
and the embedded thunk, selected `ro.hardware.gralloc=podish`, and
reached the actual GLES RenderEngine. It did **not** register
SurfaceFlinger: both actual config queries requested
`EGL_RECORDABLE_ANDROID=1`, and the fallback rejected the sole BGRA
visual. The stock service abort is `no suitable EGLConfig found, giving up`.
We do not claim video recordable support to evade this error. RGBA
producer support and the real RenderEngine output/image requirements
remain required before full stock Android acceptance. See private
diagnostic logs `/tmp/host-gl-stock-boot-dir` and
`/tmp/host-gl-stock-trace-dir` (directory paths).

## Slice 7: real RGBA producer and stock Android BufferQueue

The independent EGL configuration now prefers native visual RGBA8888
when verified. ANGLE writes RGBA in the same Metal compute pass.
KosmicKrisp/Zink's actual non-MSAA RGBA8 EGL pbuffer config stores BGRA;
the native capability query checks actual Vulkan blit/format support.
Zink records a format-converting GPU blit to **one cached optimal
conversion image per context/size**, then the same batched
image-to-shared-buffer copy. There is no per-slot conversion image,
new render context, or CPU pixel relay. BGRA output remains supported
and the Wayland XRGB fast path is unchanged. The native reader
format diagnostics now use actual GPU-produced BGRA/RGBA/RGBX data,
including forcing RGBX opaque alpha.

The native producer no longer dequeues and waits for the *next*
Android buffer after queueing a frame. That would block an actual
same-thread AImageReader consumer before it can commit the next
frame and retire the preceding display. The next acquire is at
make-current or presentation, before reserving the backing epoch.
Browser managed default framebuffer binding keeps its previous
acquire behavior.

The experimental reader also supports ESSL 1.00 external-image
shaders in actual ANGLE GLES3 contexts. It does not claim the ESSL3
external-image extension or a complete native renderbuffer
implementation. The EGL config recognizes, but returns false for,
`EGL_RECORDABLE_ANDROID` and `EGL_FRAMEBUFFER_TARGET_ANDROID`.
Stock RenderEngine's actual RGBA config fallback succeeds; neither
unimplemented capability is advertised.

### Stock Android service graph acceptance

The explicit `androidboot.podish_host_gl=1 androidboot.podish_wayland=1`
profile selects `ro.hardware.egl=podish_host`, common gralloc and
HWC `podish`, legacy GLES RenderEngine, with no guest VirGL/Venus.
The independent `androidboot.podish_direct_vulkan=1` option can select
the actual generated Vulkan HAL in the same profile; the combined
stock Vulkan WSI boot remains a separate gate. Use the built split
HAL in `/vendor/lib64/egl` (the core placeholder is overmounted by
the embedded ELF). For the diagnostic runner, the EGL directory
is a private read-only mounted directory rather than a mount of
the individual placeholder.

```sh
PODISH_HOST_GL_BACKEND=angle PODISH_ANGLE_DIR="$angle" \
  tests/gles/run-android-stock-window.sh "$base_boot_fixture" "$new_scratch" \
    "$cli" "$ndk" /tmp/a64-glue /tmp/pgr1-gralloc/gralloc.podish.so "$hwc" "$compositor"
# Or PODISH_HOST_GL_BACKEND=zink with PODISH_HOST_ZINK_LIBRARY and
# PODISH_HOST_ZINK_KOSMICKRISP_LIBRARY as in slice 5.
```

The runner turns on the experimental reader, uses a private copy of an
existing prepared Android 13 service graph and the **stock** Android
EGL/GLES loader, AImageReader/BufferQueue, actual HIDL allocation/mapper,
and production HWC Wayland protocol client. It waits for the actual
SurfaceFlinger service (not a fabricated readiness property). In both
backends:

- stock SurfaceFlinger registered; 64 legacy RenderEngine shaders
  actually compiled, without compile/link errors;
- six 97x63 RGBA GPU publications, six exact pixel samples through the
  actual `eglGetNativeClientBufferANDROID` / EGLImage API, and six real
  Wayland GPU compositions;
- two reused AHardwareBuffer IDs, two cached native producer imports
  and two cached reader imports, both readers retired; Zink six native
  refresh copies, ANGLE zero;
- the AImageReader consumer retains its current displayed image until
  the next image commitment, then returns the real retire fence to
  BufferQueue via `AImage_deleteAsync`. Host GPU epochs independently
  arbitrate actual backing lifetime.

The stock probe uses the HWC Wayland client in its test process; it
does not prove SurfaceFlinger itself composed a full Android desktop
frame. The remaining gate is real **writable native EGLImage/FBO**
output into PGR1 via the same producer epochs. No claim is made for
native protected, recordable or renderbuffer attachments yet.

Logs are the directories recorded by
`/tmp/host-gl-real-window-{angle,zink}-final-dir`. The stock Vulkan
loader and HWC regression also passed real magenta pixels, three
Wayland frames, late commit ordering, cancel/retirement, SPIR-V
triangle, and GPU fill/copy (`/tmp/host-gl-vulkan-regression.log`).

## Slice 8: stock SurfaceFlinger writes the actual HWC framebuffer target

The native Android reader and writer are enabled by actual backend
capabilities, without separate environment switches. This does not
change the capabilities of the WebGPU adapter. A native EGLImage token, its
texture siblings, and an attached framebuffer hold separate references
to one cached PGR1 image. A storage redefinition orphans the actual
native sibling, just as GL does; it does not invalidate the independent
EGLImage or an already dirty source. SurfaceFlinger uses this operation
after every frame (redefining its FBO texture to 1x1 RGB), so this is
required for its normal GL error semantics.

- ANGLE retains the actual Metal texture resource and uses
  `EGL_METAL_TEXTURE_ANGLE` for native EGLImage siblings. On
  publication it uses the existing Metal compute copy to the shared
  RGBA backing, in the current renderer's command queue.
- Zink retains the actual Gallium texture resource, uses real native
  `EGL_GL_TEXTURE_2D_KHR` siblings, and performs a Vulkan blit for the
  framebuffer orientation into the existing per-context/extent
  cached optimal conversion image before copying to the typed shared
  buffer. Both native copy paths finish real GPU work before returning.
- C# uses the same typed exclusive producer import and shared
  `ReserveWrite` / `Ready` / `TryBegin` / `Publish` lifecycle as
  Android window, Wayland and Vulkan. The framebuffer renders into
  private optimal storage; it only reserves the shared backing when
  publishing that dirty source. The scheduler waits for existing
  consumers outside the host display lock, revalidates the binding
  and handles task cancellation. After actual completion, a published
  epoch can be sampled by the existing independent compositor.
  There is no CPU pixel relay or extra renderer context.
- Native `EGL_KHR_fence_sync` and `EGL_ANDROID_native_fence_sync`
  are exposed only with the actual native finish/writer capability.
  Slice 8 originally synchronized the current GPU queue before returning
  a signaled virtual sync-file. Slice 9 adds genuine asynchronous queue
  fences while retaining a capability-based synchronous fallback. Imported native fence FDs are
  validated as typed virtual sync-files and owned by the sync object;
  client waits poll a duplicate outside the EGL lock, and a duplicate
  exported FD survives EGL sync destruction. No API grants signal
  authority to a fence observer. The browser retains its original
  managed fence path. Neither backend advertises unimplemented
  protected/recordable or server-side native fence wait capabilities.

The first writable profile is **full-overwrite RGBA8888, ordinary
2D level-zero FBO color output, one dirty image at a time per context**.
Android's HardwareBitmapUploader additionally requires a complete
level-zero RGBA/UNSIGNED_BYTE TexSubImage2D upload to the same 2D
EGLImage texture. This now uses real generated GL upload marshalling,
then the existing dirty-image GPU copy and completion fence. Partial
updates remain rejected: previous backing contents are not imported.
Arbitrary mutable EGLImage uploads, multisampled native buffers,
renderbuffer import, protected content, and general bidirectional
read/write storage semantics remain unvalidated. The original Slice 8 fence creation was deliberately synchronous;
see Slice 9 for asynchronous submission and actual completion.

### Reproduce the stock SurfaceFlinger acceptance

Build the public Android API 33 diagnostic layer (the existing Android
boot fixture supplies the actual services and stock EGL loader):

```sh
sdk="$HOME/Library/Android/sdk"
classes=$(mktemp -d)
javac --release 8 -classpath "$sdk/platforms/android-33/android.jar" \
  -d "$classes" tests/gles/SurfaceFlingerProbe.java
"$sdk/build-tools/35.0.0/d8" --min-api 33 \
  --lib "$sdk/platforms/android-33/android.jar" \
  --output /tmp/podish-sf-probe.jar "$classes/SurfaceFlingerProbe.class"

PODISH_ANDROID_SF_PROBE_JAR=/tmp/podish-sf-probe.jar \
PODISH_ANDROID_SF_SCREENSHOT=1 \
PODISH_HOST_GL_BACKEND=angle PODISH_ANGLE_DIR="$angle" \
  tests/gles/run-android-stock-window.sh "$base_boot_fixture" "$new_scratch" \
    "$cli" "$ndk" /tmp/a64-glue /tmp/pgr1-gralloc/gralloc.podish.so "$hwc" "$compositor"
# Or select Host Zink with the KosmicKrisp library as above.
```

The optional macOS screenshot test requires an accessible host window,
Swift and Python Pillow. It samples the **actual displayed compositor
output**, not a generated image; this diagnostic capture is not part
of presentation. The probe uses stock Java SurfaceControl + EGL14 to
create a visible Android layer and render eight alternating frames with
a blue quadrant. The acceptance script checks real RenderEngine FBO
publications, HWC Wayland GPU compositions, cached imports, no shm
relay, and absence of GL/shader/fence errors. Both backends on Apple
M5 Max passed: 8 real 540x320 app window transfers, 9 actual
SurfaceFlinger FBO publications (including layer removal), 2 native
writer imports reused, 14 host GPU compositions including refreshes,
and the same blue top-left/green remainder in the final screenshot.
Zink refreshed 8 distinct 540x320 reader publications; ANGLE refreshed
zero (direct sampling alias). Logs and screenshots:
`/tmp/host-gl-sf-{angle,zink}-acceptance2-dir` identifies each private
scratch directory; see `android-trial/{engine.log,output/logcat.txt,output/surfaceflinger.png}`.

The independent Bionic writer test
(`PODISH_TEST_WRITER=1 tests/gles/run-android-window.sh ...`)
also passed both backends: actual EGLImage siblings survive a deleted
source name/token, orphan/rebind retains correct GL behavior, typed
imported fence timeout/signal/FD lifetime, exact red/green/blue mapped
diagnostic pixels, three GPU frame publications and compositions,
and a worker's publication blocks until the actual compositor retires
its previously published buffer. Native-only
`tests/gles/host-gl-writer.py` checks the GPU copy and alpha/orientation
with the actual ANGLE and Zink resources. The Python generator structural
tests (11/11), targeted managed graphics tests (37/37), real Bionic
split WebGPU EGL wire fixture, and built Wasm/Chrome actual GLES3 probe
also passed; the latter showed the correct 540x320 red center and
blue-gray corner, without host Vulkan.

The HardwareBitmapUploader regression extends the same Bionic writer
test with a partial update rejection, complete asymmetric texture
upload, KHR fence, GL readback, and exact top-first mapped backing
rows. ANGLE and Zink each now perform four actual GPU publications and
three compositor frames. The pre-fix CLI failed at the full upload
with GL_INVALID_OPERATION; both repaired backends passed. This covers
the SystemUI uploader error, not the independent early HWUI crash.


## Slice 9: cross-platform asynchronous GPU submission

The native Android reader and writer no longer require
`PODISH_HOST_GL_ANDROID_READER` or `PODISH_HOST_GL_ANDROID_WRITER`;
both are selected automatically from the negotiated shared-presentation
profile and actual driver capabilities. Tests explicitly unset the
historical flags. No EGL feature is advertised when its required native
entry points or format capabilities are absent.

**One completion contract, actual backend queues.** On successful GPU
submission a `GpuSubmissionCompletion` owns a virtual sync-file and
optionally a shared backing write epoch. The active epoch advertises a
unique pending ticket tied to that fence. Wayland snapshots that ticket
before waiting; it rejects unrelated acquire dependencies, canceled
tickets and later publications, and cannot take a reader lease until
the actual GPU copy has completed. Completion publishes first and only
then signals. A failed fence reports an error, not success; uncertain
retirement keeps the backing import and epoch quarantined. Synchronous
Vulkan users of the shared API retain their previous behavior.

- **ANGLE Metal:** flush the existing renderer into its original Metal
  queue, submit the real compute copy or a command-buffer fence, and
  retain the actual native Metal command buffer. The managed completion
  worker waits for that command buffer without holding the display
  lock; the producer can return its unsignaled sync-file.
- **Host Zink:** record the real copy and barriers in Zink's existing
  batch; retain its native Gallium fence and wait on the actual Vulkan
  timeline via the driver, with no new GL/Vulkan context. Native
  framebuffer flip/format conversion still uses the cached optimal
  texture per existing context/extent.
- **ANGLE WebGPU:** flush ANGLE to its existing WebGPU queue, or submit
  canvas sampling on the same device. The nested graphic worker
  registers `GPUQueue.onSubmittedWorkDone()` and returns after
  submission, updating an independent shared completion word when
  that Promise resolves. The emulator scheduler observes it using a
  bounded timer (not an Atomics wait for GPU completion), then signals
  the same typed virtual fence. Native-style EGL fence and window
  acquire-FD support is negotiated by the updated common EGL adapter.
  The WebGPU HWC ioctl returns the real canvas-consumer retire FD.
  Old WebGPU adapters retain their synchronous ABI. Browser textures
  remain opaque WebGPU resources; they do not pretend to be host-mapped
  PGR1 pages. No host Vulkan is required.

Window swaps and writable FBO `glFlush`/EGL fence publication use the
new asynchronous native entry points when available. Ordinary EGL
queue fences cover earlier context submissions and pending backing
publications; sync-file merge retains their error/dependency semantics.
`glFinish` still waits for actual completion as required. At this
slice the native external-image reader batches still waited
synchronously; Slice 11 moves both reader retirement and explicit
`glFinish` waits to asynchronous completion. Native fence observation
still uses a managed retirement worker per submitted native fence;
it is not yet a bounded callback-based retirement pump.

The WebGPU smoke also uncovered a general browser syscall continuation
issue: blocking on `poll` saw the signaled fence on the kernel scheduler
but the final CLR continuation of the pending syscall was deferred to
the same worker's event loop. The browser-only observer now captures
the kernel synchronization context; native syscall completion continues
using the original observer path. Fence merge propagation itself is
independent of the CLR threadpool.

### Actual verification

- Bionic writer fixture, both native backends: four observed unsignaled
  ordinary/FBO fences, correct wait and independent dup ownership,
  `glFlush` followed by a queue fence, three actual GPU publications,
  shared consumer retirement wait and exact RGB mapper diagnostics.
- Bionic Android window, both native backends: eight actual unsignaled
  acquire FDs handed to Wayland, eight matching GPU compositions and
  exact external EGLImage samples. No shared-memory relay and all
  native imports retired.
- Stock Android 13 actual SurfaceFlinger and stock HWC, both native
  backends: the Slice 8 visible SurfaceControl scenario passes with no
  experimental reader/writer flags, real asynchronous submissions and
  final blue/green host window screenshot.
- i386 direct Wayland and stock Weston: eight frames/resize, actual
  epoch wait/cancel and reacquisition, actual three-slot Weston
  rendering (ANGLE 1154 / Zink 1172 transfers in the short run).
  Previous synchronous smoke was 1175 / 1185; this short, serial
  application is not a controlled performance benchmark, and no
  throughput improvement is claimed.
- Stock Vulkan loader, real PGR1 gralloc color draw, synchronization2,
  late-commit ordering, cancel and actual Wayland retirement passed
  (`/tmp/host-gl-async-vulkan-regression.log`).
- Actual Wasm/Chrome: generated AArch64 GLES3 fixture exercises queue
  fence creation/merge, guest poll, window producer fence, asynchronous
  canvas retire fence; the screenshot is 540x320 with red center and
  (32,64,128) corner. A second **dynamic Bionic split EGL** fixture
  uses actual gralloc fd allocation, native-window hooks, stock NDK
  EGL entry points and `eglCreateSyncKHR` / native fence FD dup. Four
  GPU-only swaps reuse two slots with real canvas-retirement FDs,
  and the 540x320 screenshot has red center and blue corner. This is
  not a full Browser Android service graph/SF desktop acceptance.

Reproduce the second Browser fixture with a fresh output directory:

```sh
graphics/build-android-generated-glue.sh "$ndk" "$mesa" "$browser_glue" libGLES_podish_webgpu.so
tests/android/build-webgpu-window-fixture.sh "$cli" "$android_root" "$ndk" "$mesa" "$browser_glue" "$scratch"
cp -R "$scratch/.fiberpod/oci/images/arm64@localhost_generated-gles-window_dev" "$wwwroot/generated-gles-window"
GLES_PROBE_IMAGE=/generated-gles-window/image.json \
GLES_PROBE_EXPECTED='PASS: Android GLES3 EGL window submitted 4 asynchronous GPU-only frames' \
  node tests/android/run-generated-gles-browser.mjs "$wwwroot" /tmp/webgpu-window.png
```

Use the normal Wasm/ANGLE WebGPU publish instructions and the actual
stock Bionic runtime fixture from Slice 8. Diagnostic logs:
`/tmp/host-gl-{angle,zink}-async-{final,window}.out`,
`/tmp/host-gl-sf-{angle,zink}-async-final-dir`,
`/tmp/host-gl-async-browser-{final,window}-run.log`, and
`/tmp/host-gl-async-browser-{final,window}.png`.

## Slice 10: integrate the upstream lightweight Vulkan passthrough

Merged upstream `feature/android13-emulator` at `8086fc8c` into the Host
GL branch. The new generated Vulkan passthrough remains the implementation;
the superseded `DirectVulkanDevice.AsyncAcquire.cs` and
`DirectVulkanDevice.NativeBuffers.cs` are not restored. Its
`DirectVulkanNativeBuffers.cs` uses the same
`GpuSubmissionCompletion` contract as Host GL: advertise the actual
submitted release-copy fence and exact pending publication ticket;
publish before signaling success; reject failed imported fences.
A native wait failure with no established retirement retains the private
native fence and active backing epoch until device-idle/device-lost
cleanup. Explicit image destruction cannot release that backing while
retirement is uncertain. Both the guest dependency wait and actual
consumer retirement wait remain separately bounded, without holding
the owner/queue gate. Driver identification reuses the Host GL
KosmicKrisp helper, preserving upstream optional VVL loader selection.

The upstream scheduler-wide Browser async syscall completion context
(`e6bf4b8d`) replaces the narrower Slice 9 observer implementation,
including safe consumption after task retirement. The common Python
generator keeps the new Vulkan LP64 schemas and the existing GLES
fence negotiation/embedded ELF without compiler dependencies.

Integration verification (Apple M5 Max):

- Native AArch64 and dual SMP CLI builds; full 1.5m native Core suite
  2519 passed, 1 skipped; Wayland 49 passed; Python generator 15
  passed; generated C# dispatch/layout smoke; host and guest ABI
  audits each 658 aggregates / 3673 member offsets, zero differences.
- Actual native ANGLE and Zink stock SurfaceFlinger/HWC and screenshot
  tests, native asynchronous FBO fences and exact pixels, i386
  Wayland epoch wait/cancel/resize and stock Weston (1160 / 1174 GPU
  transfers) all passed.
- Actual published Wasm/Chrome generated GLES3 queue/window/canvas
  fence and merge/poll fixture, dynamic split Bionic EGL four-frame
  window fixture, and both correct pixel screenshots passed with
  upstream scheduler-wide completion.
- Full Vulkan passthrough acceptance: standard and API ceiling
  workloads, 8300 dispatch wrappers, native SMP recording peak 4,
  VVL zero errors, abnormal native retirement and intentionally
  blocked native dependency quarantine. Real stock Vulkan PGR1
  three-frame/sync2 presentation passed both with and without VVL
  (zero VVL errors); the test now hands an observed unsignaled
  Vulkan release fence directly to Wayland before waiting, in
  addition to the earlier delayed-commit and cancellation oracles.
  The four-vCPU PGR1 variant with VVL and bounded-acquire timeout
  also passed all three frames and zero VVL errors.

Logs: `/tmp/host-gl-merge-vk-acceptance/`,
`/tmp/host-gl-merge-vulkan-pgr1{,-vvl}.log`,
`/tmp/host-gl-merge-core-full.log`,
`/tmp/host-gl-sf-{angle,zink}-merge-dir`,
`/tmp/host-gl-merge-browser{,-window}-run.log`.


## Slice 11: asynchronous EGLImage reader retirement and glFinish

No new guest ABI, explicit feature switch, host GPU context or shared
allocator is introduced. The guest still sees synchronous GL semantics:
`glFinish` returns only after its actual queue and context-local pending
publications retire (or reports GL failure).

- **ANGLE Metal external image:** acquire the exact published consumer
  lease before binding the alias. Draw normally, submit a real Metal
  queue fence through the existing Host ANGLE renderer and retain all
  reader leases for that draw until its actual command-buffer retirement.
  The native queue submission is immediate, so an idle context cannot
  strand an unsent reader while a cross-context producer waits to write.
  All external images sampled by one draw share the same fence.
- **Zink/KosmicKrisp external image:** the existing optimal texture is
  populated by a real ordered Vulkan buffer-to-image copy, submitted
  without waiting in GL dispatch. The copy's Gallium fence owns the
  backing reader until retirement. A later sample of the private
  optimal texture needs no backing reader after that copy; multiple
  siblings of the same EGLImage reuse the exact publication and native
  texture. No CPU pixel transfer or duplicate upload.
- A native failure releases a reader only if retirement was proven;
  uncertain retirement quarantines the exact lease, import and driver.
  Proven failed retirement prevents future sampling while allowing
  native cleanup. EGLImage destruction retains the mapped allocation
  until any outstanding native uses retire.
- **Native glFinish:** submit an actual queue fence, merge earlier
  pending writer and reader completions, and return a pending
  `IAsyncIoctl` instead of waiting on the emulator scheduler or display
  lock. For dirty FBO output, wait for the previous import write and
  actual consumer retirement, revalidate the guest binding, submit the
  copy, then wait for the resulting publication and queue fence.
- **WebGPU glFinish:** the Browser inode uses the same asynchronous
  ioctl mechanism. Flush ANGLE, observe the real WebGPU queue Promise
  using the existing scheduler-polled token, and resume the caller
  without allocating a guest sync-file. Failed submission/completion
  reports GL_INVALID_OPERATION; it cannot masquerade as GPU success.
- `VirtualGpuFence.WaitForRetirementAsync` registers a task-scope
  scheduler continuation without an interruptible guest signal token.
  An ordinary guest signal cannot complete the fence; task retirement
  removes the continuation without canceling submitted native work.
  No GPU wait holds the display owner lock on the normal async path.

At Slice 11 this was immediate draw-boundary submission, not
multi-draw coalescing or a unified hardware timeline. Slice 12 adds
bounded alias batches and a shared nonblocking native retirement pump.
Texture destruction/driver teardown may still drain in-flight
retirement, old native artifacts retain their compatibility path,
and explicit readbacks/other GL synchronization calls can still block.

### Verification (Apple M5 Max)

- Native real AArch64 Bionic external-image fixture: exact samples and
  eight GPU transfers/compositions, two siblings per backing, all
  native imports retired. ANGLE 17 asynchronous draw retirements;
  Zink exactly eight asynchronous refresh copies (one per publication).
- Native real Bionic FBO fixture: actual consumer retirement blocks
  the writer's glFinish, while the separate guest context completes a
  separate GPU draw and commits the next frame. SIGUSR1 does not
  interrupt the GPU wait; the signal is delivered
  after retirement. Exact mapped GPU pixels, three real GPU publications
  and three matching compositor frames, real queue fences on both drivers.
- Native real stock Android service graph, SurfaceFlinger RenderEngine
  64 shader cache, six stock BufferQueue/AImageReader frames, eight
  SurfaceControl app transfers and nine actual writable-FBO
  publications/HWC compositions; valid desktop screenshots on both.
- i386 direct Wayland eight frames/resize plus actual reader epoch
  wait/cancel, and stock Weston (1153 ANGLE / 1161 Zink transfers
  with matching compositions), both pass. A small 10,000 ordinary draw
  i386 workload bounded by real glFinish completed in 18.466 ms
  (ANGLE) / 14.463 ms (Zink); not a controlled throughput comparison.
- Published Wasm + Chrome: real generated GLES3 glFinish returns only
  after WebGPU completion; queue/window/canvas fence and merge/poll
  smoke continue to pass. Generated and split Bionic window screenshots
  have the expected red center and (32,64,128) / blue corners.
- Native dual Core suite 2520 passed, 1 preexisting skip; Wayland 49
  passed, including the new task retirement/signal test in Core.

Logs: `/tmp/host-gl-final-{angle,zink}-{WRITER,READER}.log`,
`/tmp/host-gl-finish-signal-{angle,zink}.log`,
`/tmp/host-gl-reader-sf-{angle,zink}-dir`,
`/tmp/host-gl-finish-browser-final2.log`,
`/tmp/host-gl-finish-browser-window.log`,
`/tmp/host-gl-finish-wayland-{angle,zink}`,
`/tmp/host-gl-finish-core-final-retry.log`.


## Slice 12: bounded alias batches and shared native retirement pump

**Batching on the existing context.** ANGLE Metal now keeps exactly one
open alias-reader batch on its current host binding. The batch retains
each unique image and its exact consumer lease. Each subsequent draw
must still be admitted against the same published ticket, using
`ConsumerLease.TryAdmitAgain(ticket)`; this does not allocate another
lease and cannot admit a late reader across a writer reservation.
No native texture, GPU device or context is created for batching.

A batch submits one real queue fence at the earliest of:

- 64 accepted draws or 64 distinct retained images;
- the 1 ms kernel scheduler deadline (scheduler tick resolution, not a
  hard real-time guarantee);
- a host binding switch/unbind, EGL operation, explicit GL flush/finish,
  readback or GL fence/wait operation.

The deadline is necessary even if no further GL calls arrive: a
Vulkan/GL producer can reserve a backing while the current context is
idle. The exact previously admitted reader survives until actual
native retirement, and a new writer never waits for an unsubmitted
batch indefinitely. Pending texture sibling deletion retains the image
and its mapped pages through the batch; publication records are
installed before dropping the open batch's references. Zink continues
to submit exactly one optimal-texture refresh per new publication;
it does not retain a backing reader for repeated private-texture draws.

**One native observer, not a blocking wait/task per fence.** The updated
native artifacts expose `poll_linear` and `poll_fence`:

- Metal checks the retained MTLCommandBuffer status without waiting.
- Zink polls the actual submitted Gallium/Vulkan timeline fence with
  timeout zero. Its bridge also retains the actual VkResult from the
  timeline wait to distinguish a hard native failure from timeout.
- Both return 1=pending, 0=retired success, -2=proven retired failure,
  -1=unproven/invalid; only terminal proven retirement consumes the
  corresponding native token or clears the import's pending state.

`NativeGpuRetirementPump.Shared` uses one active process-wide poll
worker. It scans every outstanding fence independently, wakes immediately
on new work, uses a 1 ms wait between pending-fence scans,
and exits after 25 ms idle. There is no blocking per-fence wait on
this worker, nor a submission-order completion dependency between
unrelated fences. Each retirement callback releases its exact reader
or publishes its write before signaling the virtual fence. Device loss
or unproven retirement cannot authorize early reuse. The pump bounds
active observer workers, not the number of GPU commands that a guest
can submit; a hard in-flight queue quota would be separate asynchronous
backpressure. Older artifacts lacking the poll entry points retain
their actual blocking-wait compatibility path. Browser WebGPU already
uses its existing Promise and kernel timer observation, unchanged.

### Verification and measured reduction (Apple M5 Max)

The same real Bionic 97x63 reader fixture now makes 32 consecutive draws
per normal sample, plus 130 draws before an idle wait, for 642 draws
over eight publications and sibling texture lifetimes. It checks
exact pixels, distinct contexts, deadline progress and the batch
size cap. The baseline CLI is Slice 11 (`67cd899a`), using the same
new native driver artifacts but its original wait entry points.
Three alternating baseline/optimized runs:

| Metric | Slice 11 | Slice 12 |
| --- | ---: | ---: |
| Bridge-injected Metal queue fences for 642 alias draws | 642 | 19 |
| Largest alias batch | 1 draw | 64 draws |
| 32-draw sample plus diagnostic readback, median of run medians (first sample excluded) | 2.278 ms | 1.018 ms |

This is 97% fewer bridge-injected retirement fences and approximately
55% lower median elapsed time for this small workload, not a claim about
all GLES applications. Each run still renders exactly the same pixels;
Zink performs eight GPU refresh copies for all 642 draws. For
reproduction, use `tests/gles/run-android-window.sh` with
`PODISH_TEST_READER=1`. The **test-only** option
`PODISH_TEST_READER_BASELINE=1` accepts the Slice 11 ANGLE CLI and
asserts its per-draw fence count. The fixture emits `READER_TIMING_NS`;
exclude the first sample of each run for pipeline warmup. It does not
change production behavior.

- Pump unit tests: one still-pending fence does not block 256
  independent completions; one worker, exact retirement callbacks,
  poll/callback failure isolation. Shared epoch test ensures repeated
  admission cannot cross a writer reservation or use a stale ticket.
- Native ANGLE and Zink real Bionic FBO fixture: three publications,
  exact pixels, SIGUSR1 and separate guest-context glFinish progress.
- Both stock Android SurfaceFlinger/RenderEngine/HWC scenarios,
  actual GPU producer/reader/FBO presentation and screenshot passed.
- i386 direct Wayland resize and epoch wait/cancel; stock Weston
  1367/1354 transfers and matching GPU compositions in the short run
  (prior smoke 1153/1161). Not a controlled general frame-rate benchmark.
- Native dual Core 2523 passed, 1 preexisting skip; Wayland 49 passed.
  Native host artifacts rebuilt; Wasm publish and real Chrome GLES3
  glFinish/queue/canvas fence and dynamic split EGL four-frame smoke
  passed, with expected screenshot pixels.

Logs: `/tmp/host-gl-batch-{baseline,optimized}-{1,2,3}.stdout`,
`/tmp/host-gl-batch-final-{angle,zink}-{READER,WRITER}.log`,
`/tmp/host-gl-batch-final-sf-{angle,zink}-dir`,
`/tmp/host-gl-pump-wayland-{angle,zink}`,
`/tmp/host-gl-batch-core.log`, `/tmp/host-gl-batch-browser.log`.

## Android native EGLImage row-order correction

A real Godot GLES3 game showed vertically inverted text, even though the
host and AArch64 GLES3 reversed `glBlitFramebuffer` tests passed. The
existing stock SurfaceControl probe was also inverted: its blue scissor
starts at GL `(0, 0)` (lower-left), but the old screenshot check erroneously
accepted blue in the upper-left.

The native EGL window and native-buffer texture contracts are distinct.
Window presentation converts its draw storage to top-first scanout rows.
An EGLImage texture aliases native-buffer rows; copying a privately
rendered EGLImage sibling to the backing must preserve texture row order.
Android 13 GLES RenderEngine's offscreen projection deliberately uses the
top of the display as the GL viewport's first row
([AOSP Android 13 GLESRenderEngine](https://android.googlesource.com/platform/frameworks/native/+/android-13.0.0_r83/libs/renderengine/gl/GLESRenderEngine.cpp)).
A second flip during private EGLImage publication inverted the final
composition and asymmetric texture uploads. Keep window conversion as-is;
ANGLE uses the same GPU compute pass with an explicit row-order mode, and
Zink preserves the native texture rows on its existing GPU queue.
No guest GL state, CPU readback, capability advertisement, or compositor
orientation workaround is added.

The corrected stock screenshot acceptance samples the blue lower-left
quadrant and green in all others. The old screenshot and both old native
writer drivers fail this correct interpretation. Rebuilt ANGLE and Zink
pass host writer, window copy, actual BGRA/RGBA/RGBX reader row samples,
AArch64 Bionic asynchronous EGLImage upload/retirement tests, and actual
Android BufferQueue/SurfaceFlinger/HWC composition with the correct lower-left
blue quadrant. External evidence:
`/private/tmp/podish-game-hwui-debug.qswy0C/`:
`host-writer-orientation-{old,new}-{angle,zink}.log`,
`host-reader-orientation-new-*`, `bionic-writer-orientation-{angle,zink}.log`,
`sf-orientation-angle2.out`, and `sf-orientation-zink.out` with actual raw
screenshots in the corresponding `android-trial/output/` directories.
