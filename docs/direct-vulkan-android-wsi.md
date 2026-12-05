# Direct Vulkan Android WSI: stage 7a transfer-only shared native buffers

**Status:** experimental, macOS opt-in, real GPU producer-to-existing
Wayland compositor path. Stock Android 13 loader's WSI extension
negotiation and actual gralloc allocation/import are tested. A complete
Android application ANativeWindow swapchain, SurfaceFlinger composition,
arbitrary swapchain usages and asynchronous acquire are **not** implemented
or claimed. Default Venus and ANGLE selection is unchanged.

## Existing Android graphics object path

1. ReDroid's patched `gralloc.podish` (Android gralloc0 HAL) creates a
   small Vulkan layout instance/device, queries a linear image's
   subresource layout and requirements, and creates an independent
   mappable HOST3D Venus blob with blob ID zero on `/dev/podish-vulkan`.
   The size is aligned to the host blob alignment. PRIME export makes a
   guest file description; the gralloc handle has one fd and eight ints
   (PGR1 magic, dimensions, Android format, pixel stride, byte stride,
   offset, allocation size). The allocating context/DRM fd can close:
   the exported fd retains the resource and its renderer context.
2. `VirtioGpuNode.Resources.cs` recognizes a typed PrimeInode, not a
   generic host fd. The Venus Resource owns the host SHM fd, mapping
   backing and context, with independent handle/PRIME/scanout references.
   It releases the renderer resource, host fd and backing only when its
   last reference drops. An imported context retains its own native
   resource association. The existing PRIME fd is an emulator object,
   not a raw Darwin fd exposed to the guest.
3. SurfaceFlinger normally composites an HWC client target using the
   chosen Android RenderEngine. ReDroid HWC bridge reads the exact
   PGR1 shape and invokes `podish_wayland_present_dmabuf` in
   `android/hwc/wayland.c`. The helper passes fd through SCM_RIGHTS
   to a single linear plane and an explicit acquire fence, and retains
   a release fence until Wayland retires the frame.
4. `LinuxBufferParamsResource` validates fd kind, format, dimensions,
   modifier, pitch, offset and allocation bounds, creates a retained
   VenusScanoutBuffer, and transfers the reference to wl_buffer.
   Frame presenter holds a separate lease while using the GPU buffer.
   `DesktopVulkanRenderer.ImportTexture` uses
   `podish_compositor_texture_import_fd`. In
   `scripts/apple/venus/compositor.mm` the Diligent/KosmicKrisp
   compositor maps the actual host SHM allocation, imports it as
   `VK_EXTERNAL_MEMORY_HANDLE_TYPE_HOST_MAPPED_FOREIGN_MEMORY_BIT_EXT`
   backing of a Vulkan storage buffer, and samples its linear pixels in
   the shared-buffer GPU shader. No CPU pixel copy/upload. On
   replacement/destruction, texture/lease retirement waits for the
   actual compositor submission serial; Wayland release then allows
   HWC to signal the retire sync file.
5. Existing VirGL path is different: it exposes a retained Metal
   texture through the trusted host-private
   `vkPodishGetMetalTexture`/`vkPodishImportMetalTexture` support
   in the KosmicKrisp patch. Import checks the actual MTLDevice,
   texture dimensions, sample count, usage, format and heap, then
   retains the texture and registers heap residency. This is not
   permission to reinterpret a VkImage from another VkDevice or
   another driver. Native ANGLE and WebGPU have different texture/fd
   domains; they are not treated as Venus PRIME here.

## Host capability evidence and selected path

Independent native `tests/vulkan/native-shared-capability-probe.c` queries
actual Vulkan 1.1 host drivers (no emulator or fake capabilities).
Apple M5 Max, bundled KosmicKrisp and MoltenVK 1.4.1:

| Capability | KosmicKrisp | MoltenVK |
| --- | --- | --- |
| VK_EXT_external_memory_host | yes | yes |
| minImportedHostPointerAlignment | 16384 | 16384 |
| RGBA8/BGRA8 linear HOST_MAPPED_FOREIGN import, transfer src/dst | success, IMPORTABLE | success, IMPORTABLE |
| RGBA8/BGRA8 linear import with COLOR_ATTACHMENT | VK_ERROR_FORMAT_NOT_SUPPORTED | VK_ERROR_FORMAT_NOT_SUPPORTED |
| same with COLOR_ATTACHMENT + SAMPLED | VK_ERROR_FORMAT_NOT_SUPPORTED | VK_ERROR_FORMAT_NOT_SUPPORTED |
| VK_EXT_external_memory_metal | yes | yes |
| VK_EXT_metal_objects | not advertised | yes |

Both support the exact transfer domain. Neither can use the existing
PGR1 linear backing as a native Vulkan color attachment with the
tested external-memory handle type. Do not create that image anyway
or pass a VkImage/DeviceMemory across devices. This first stage chooses
the shortest valid path: **render/clear optimal image on producer GPU,
copy on GPU into a real imported transfer-only linear image**, and pass
the same PGR1 fd to the existing compositor. A direct transfer clear
can write the imported image itself. This does not claim zero GPU
copies for an optimal render target; it does guarantee no CPU pixel
intermediate in the tested presentation path.

The host compositor uses a distinct VkDevice from the producer.
Separate mapped views of the same emulator-owned allocation are
legitimately imported into each device via the host-pointer
extension. Actual test includes MoltenVK producer + KosmicKrisp
compositor, with no cross-driver Vulkan object handles.

## Thin Android HAL and authoritative import

Opt-in requires `PODISH_DIRECT_VULKAN_HAL=1`,
`PODISH_DIRECT_VULKAN_NATIVE_BUFFER=1`, trusted
`PODISH_DIRECT_VULKAN_LIBRARY`, macOS and a configured Venus renderer
for the PRIME backing. Host instance uses actual Vulkan 1.1 for
external-memory capability queries only in this profile; guest core
still reports 1.0. The host enumerates the external-memory-host
extension, queries actual alignment and importable compatible image
properties, caches physical capability under the existing owner gate,
and only then offers the private Android extension v7. Device creation
accepts only that exact private extension name in this experimental
HAL mode, enabling the host external-memory-host extension, not
host WSI.

Four HAL-only entries, using the same pinned registry's disabled
Android extension signatures, are generated by the existing
Python-only ELF emitter: GetSwapchainGrallocUsageANDROID,
GetSwapchainGrallocUsage2ANDROID, AcquireImageANDROID and
QueueSignalReleaseImageANDROID. The ordinary token ELF has no
new extension names. Private HAL veneers are present in its ELF
but execution and extension enumeration require the actual
enabled device/profile. No native pointers ever returned to guest.
No new guest libc glue.

Accepted import:
- VkImageCreateInfo with one known VkNativeBufferANDROID pointer;
  optional exact VkSwapchainImageCreateInfoANDROID (usage zero,
  no further pNext) as emitted by Android 13 loader. No shared/
  protected/persistent swapchain or new arbitrary pNext features.
- RGBA8, 2D one mip, layer, sample, exclusive, dimensions at most
  1024 by 1024 in existing resource profile, transfer destination
  plus optional transfer source; actual gralloc RGBA/RGBX PGR1.
  Actual HW_RENDER/GPU_RENDER_TARGET producer flags, and texture
  consumer flags only for transfer-source usage. Color, sampled and
  storage attachment usage rejected; no BGRA direct profile yet.
- Exact LP64 native handle structure, dimensions, format, pixel and
  byte stride, offset zero, allocation size, checked multiplication/
  bounds. The fd must pin an actual read/write Venus PrimeInode
  referencing a standalone independently-created mappable blob
  (ID zero, no accompanying resource commands). No arbitrary host
  file, guest mapping address, or generic Linux fd. One active
  direct producer lease per resource, shared context/resource
  reference retained while native import lives.
- Create an actual native LINEAR image with locally reconstructed
  VkExternalMemoryImageCreateInfo. Query real native layout and
  requirements; exact matching pitch/offset, allocation size and
  alignment. Map only the typed resource's retained host fd,
  call vkGetMemoryHostPointerPropertiesEXT, intersect actual
  compatible native memory bits and host-visible/coherent memory
  flags. Allocate using local VkImportMemoryHostPointerInfoEXT,
  bind image at offset zero. No guest pointers into driver structs.
  Native image and native memory are host-managed; no guest
  allocation token or rebind. Actual image requirements are returned,
  not fabricated zero. Charges against existing allocation quotas.
- On failure destroy any native image/memory before unmap/release;
  on success retain the lease through image/session destruction.
  Ordinary command-pool-before-image-before-memory teardown is
  preserved. Pending driver failure never frees resources still
  possibly in flight. File descriptor pins are exact file
  descriptions with SMP identity-checked close, not recyclable
  guest fd numbers.

## Actual synchronization domain

The existing direct bridge is synchronous. Acquire accepts -1 or a
real already-signaled emulator sync file only. It consumes a supplied
fd even when subsequent image/sync validation fails, matching Android
ownership (identity-checked under SMP; non-fence input rejected).
Never wait under the direct owner gate for an unsignaled external
fence which might require a later guest HWC thread. Such input is
consumed and rejected, not treated as ready. An actual native empty
queue submit signals an optional same-device typed semaphore and
fence, then waits for native completion. Guest binary semaphore
state updated only on completion.

Each imported image has acquired state and monotonically advancing
acquisition epoch. Record and submit verify ownership and epoch;
no use before acquire, resubmit after release/reacquire, duplicate
producer or release of undefined/unpresented content. The guest-only
PRESENT_SRC_KHR layout translates to native GENERAL for a proven
transfer-destination image, with real transfer-write to host-read
barrier. Reverse acquire transition uses real host-read to transfer
write dependency. Only the exact transfer/present layout and access
masks are supported. Native QueueSignalReleaseImageANDROID consumes
actual completed same-device wait semaphores in a real native submit,
waits for GPU completion, marks image released and returns a
CLOEXEC emulator sync-file which is actually ready after the wait
(-1 is also valid after completion if fd allocation fails).
No arbitrary native sync-file export assumed on Darwin.

The guest BufferQueue/HWC protocol must respect compositor release
before re-acquiring a buffer. The same backing can be held by
compositor/PRIME references after producer image destruction.
A guest-supplied sync-file is not a global proof against every
misbehaving guest renderer writing its own shared allocation;
the legitimate Android ownership protocol and fence handoff remain
required. Actual presentation fixture uses two buffers, never
writes the currently leased one, waits for its HWC retirement
and re-acquires that real fence.

## Android loader and gralloc integration

Evidence: AOSP Android 13 tag
[driver.cpp](https://android.googlesource.com/platform/frameworks/native/+/android-13.0.0_r1/vulkan/libvulkan/driver.cpp)
maps public KHR_swapchain to the private native_buffer extension on
device creation and maps private v7 enumeration to public swapchain
v68. Its [swapchain.cpp](https://android.googlesource.com/platform/frameworks/native/+/android-13.0.0_r1/vulkan/libvulkan/swapchain.cpp)
implements Android surface, ANativeWindow dequeue/create-image,
acquire and queue-buffer/release in libvulkan itself. The stock
implementation passes NativeBufferANDROID plus the zero-usage
SwapchainImageCreateInfoANDROID chain for ordinary swapchains.
v8 deferred BindImageMemory2 swapchain import is not implemented or
advertised. No guest implementation of libvulkan, ANativeWindow
or swapchain helpers was recreated.

The independent **unmodified stock loader** fixture negotiates
KHR_surface + KHR_android_surface + KHR_swapchain (v68), creates
a real application device, and resolves stock surface, swapchain,
acquire and present procedures. It then loads the actual built
`gralloc.podish.so` allocator, which uses a separate stock-loader
layout device, allocates a real native handle/PRIME and invokes
the same private HAL veneers manually on the stock-created app
device. A public stock queue/command buffer does native clear
into this native buffer; private release returns actual ready
fence and test-only mapping verifies 1024 magenta pixels. Old
stock triangle and fenced fill/copy remain working.
**This is not a call to vkCreateSwapchainKHR with a real Android
ANativeWindow**. Do not claim that milestone.

`0008-direct-vulkan-gralloc-transfer-profile.patch` changes only
the existing PGR1 gralloc's layout query when the explicit
`ro.hardware.vulkan=podish-direct` property is selected: API 1.0,
linear transfer-only usage. Old Venus workflow unchanged.
The separate NDK gralloc build applies this patch; generator needs
no NDK. Device allocation and validity remain existing PGR1.
No automatic Android boot property/driver selection added.

## Actual presentation acceptance

`run-native-buffer-present.sh` builds a Bionic test using the
existing unmodified Android HWC `wayland.c` helper (test-only NDK),
uses the original CLI Diligent Vulkan compositor. Two real PRIME
allocations, three frames red/green/blue, optimal GPU source to
imported linear image GPU copy, queue-completion acquire sync fd,
HWC SCM_RIGHTS DMA-BUF + explicit sync, actual compositor imports
and replacement retirement, feeds returned HWC retire fence back
to the direct acquire on the first buffer. No guest mmap/pixel
readback in the presentation-mode test. Real separate offscreen
test-only mapping checks actual 1024 red then green pixels on
the same native import path. No screenshot or compositor pixel
readback is used to claim visual correctness; engine logs record
three accepted GPU buffer compositions on both producers, and
actual release fence readiness is checked.

## Remaining Android WSI work

- The AOSP 13 surface-capabilities implementation hardcodes a
  broad supported usage set including color, sampled, storage and
  input attachment; this experimental private transfer-only
  profile cannot change that stock claim. Its gralloc usage query
  rejects unsupported requests rather than lying or falling back
  to CPU. Need an actual optimal color rendering path with
  explicit GPU resolve/copy at release to PGR1 (and acquire/import
  preservation when needed), or dedicated shareable Metal/IOSurface
  texture-backed gralloc with validated same-Metal-device import/
  export and new compositor resource type. A raw VkImage cannot
  cross VkDevice or driver. Host Metal interop capability alone
  is insufficient to claim it can import a particular image.
- Need asynchronous external fence completion (including pending
  native fence and guest HWC release) with scheduler integration,
  retained owner/session/native resources, cancellation and clean
  destruction; the current synchronous gate cannot wait for
  guest-thread-dependent future signals. Real Android dequeue can
  supply pending fences, so ready-only acquire is not a production
  swapchain solution.
- Real app Surface/ANativeWindow, Android BufferQueue/SurfaceFlinger
  presentation and full gralloc/HWC client target composition
  are next integration steps. No fake ANativeWindow used. Larger
  dimensions, BGRA, sampling and format/profile capabilities need
  normal Android app validation. The current existing HWC fallback
  tries wl_shm on failed dmabuf; before enabling production direct
  graphics designate its buffers/profile as GPU-only and fail/
  recover without silently invoking CPU fallback. The test uses
  the native dmabuf helper directly (no fallback).
- Actual SurfaceFlinger/RenderEngine needs renderable and sampleable
  resources for app layers/client target, not merely a transfer
  window producer. Keep existing Venus/ANGLE defaults until
  that runs. WSI extensions beyond ordinary FIFO/native window,
  swapchain aliases, shared/persistent images, HDR/color spaces,
  unimplemented native buffer variants remain out of scope.

## Linux Wayland design

A future Linux guest Vulkan ICD personality can reuse the same
host-owned typed resource, external image import, GPU copy and
completion/lease backend. Unlike Android libvulkan, Linux Wayland
WSI is ICD-owned: generated ICD loader negotiation and guest
Wayland `wl_surface`/swapchain protocol veneer must implement
the valid platform ABI and use actual linux-dmabuf/explicit sync.
It can use the same emulator PrimeInode and compositor GPU buffer
lifetime, but Linux ICD cannot expose host fd/Metal handles nor
reuse Android's native_handle or assume host Wayland compositor.
First expand the common host renderable/fence/lease domain;
then implement Linux personality separately. No Linux ICD
implementation in this stage.

## Stage 7a verification (2026-12-05)

| Independent test | Result |
| --- | --- |
| Native capability probe | Both drivers; 16 KiB host pointer alignment, transfer importable, color attachment import unsupported |
| Direct Bionic native-buffer probe | Both drivers, Native and SMP; actual optimal-to-linear GPU copy, 1024 red/green pixels, real semaphore/fence, ready sync-file, stale epoch/pointer/fd rejection |
| Four concurrent PGR1 lifetimes | Both SMP drivers PASS, including abandoned imported memory held after guest PRIME/context close and owner teardown |
| Existing HWC Wayland presentation helper | Both producers; two buffers, three actual GPU compositions each in original Diligent CLI compositor, retire/reacquire PASS, no guest pixel mapping |
| Stock Android loader + real gralloc | Both drivers, Native and SMP; native_buffer v7→swapchain v68, actual allocator native handle import, stock public GPU clear 1024 magenta pixels; stock triangle 288/736, fence 4096 bytes, descriptor cleanup PASS |
| Old complete direct core matrix | All 8 dual-driver × Native/SMP × token/HAL draw+compute+sync+transfer runs PASS |
| Old stock loader (WSI opt-in disabled) | Native dual-driver create/draw/fenced readback and cleanup PASS |
| Native Core | 2452 passed, 1 skipped, 0 failed |
| Native/SMP CLI Release build + Native CLI publish | PASS |
| Compiler-free bridge generation | 9/9 generator tests, Python/shell-only PATH GenerateGraphicsBridge PASS |
| Missing trusted validator, generated/legacy i386 GLES, Venus and unavailable-direct-driver fallback | PASS |

Reproduction environments (substitute actual trusted native driver,
Android 13 rootfs, CLI and renderer paths):

- `PODISH_VK_NATIVE_BUFFER=1 PODISH_VK_VENUS_RENDERER="$renderer"`
  with `tests/vulkan/run-direct-bridge.sh`, set
  `PODISH_VK_SMP=1` for the SMP CLI.
- Build actual gralloc via `android/build-gralloc-hal.sh`.
  `PODISH_VK_STOCK_NATIVE_BUFFER=1`,
  `PODISH_VK_GRALLOC_LIBRARY="$gralloc"`,
  `PODISH_VK_ANDROID_STUB_HEADERS="$mesa/include/android_stub"`,
  `PODISH_VK_VENUS_RENDERER="$renderer"`,
  NDK `CLANG`, `PODISH_VK_STOCK_DRAW=1` and the trusted shader
  validator with `tests/vulkan/run-android-vulkan-loader.sh`.
- `tests/vulkan/run-native-buffer-present.sh CLI ROOT DRIVER RENDERER NDK_CLANG`
  and `PODISH_VK_PRESENT_LOG` for actual compositor import logs.

Local acceptance logs:
`/tmp/stage7-caps.log`, `/tmp/stage7-native-smp*.log`,
`/tmp/stage7-present-*.log`, `/tmp/stage7-present-engine-*.log`,
`/tmp/stage7-stock-native-*.log`, `/tmp/stage7-stock-regression-*.log`,
`/tmp/stage7-regression-*.log`, `/tmp/stage7-gralloc-build.log`,
`/tmp/stage7-native-core.log`, `/tmp/stage7-{build,smp-build,native-publish}.log`,
`/tmp/stage7-{generator,python-only,validator-missing}.log`,
`/tmp/stage7-gles-*.log`, `/tmp/stage7-venus*.log`.

## Stage 7b: independent backing and virtual fence ownership

This section supersedes the stage 7a requirement for a Venus renderer in
the direct transfer-only profile; the Vulkan usage/WSI limitations above
remain. The stage 7a reproduction flags describe its historical tree.

### Scope and architecture

- `SharedGpuPrime` recognizes an emulator-owned, typed
  `ILinearGpuPrimeFile`, whose provider implements `ILinearGpuBacking`.
  The common lease validates RW access, exact allocation size, host
  extent, power-of-two alignment, and exclusive direct producer claim.
  It maps only the provider's own fd; no guest address or native fd
  number is accepted. Wrong fd types, invalid layouts, and duplicate
  producer imports still fail closed. The host must support the
  advertised import and alignment within the host page domain.
- `SharedGpuBackingDevice` is a new allocator, independent of a Venus
  Resource/Context, renderer, or protocol submission. On macOS the
  opt-in is `PODISH_DIRECT_VULKAN_NATIVE_BUFFER=1`; the existing HAL and
  trusted direct driver/validator opt-ins remain separate. The allocator
  creates private mode-0600 unlinked file-backed MAP_SHARED pages with
  close-on-exec and preallocated storage. Neither path nor fd is
  guest-configurable. This implementation uses managed file creation to
  avoid the Darwin variadic shm_open/fcntl ABI; the OS may use storage
  backing, so this is not a claim of RAM-only allocation. There is no
  CPU pixel staging in the producer/compositor path.
- One provider reference is retained by the guest PRIME open file;
  SCM_RIGHTS/dup share VFS fd ownership. Direct Vulkan's native image
  and the compositor independently retain the provider; each uses a
  separately validated shared mapping in its own native device. No
  VkImage/VkDeviceMemory/native handle is cast between devices or
  drivers. The file-backed MMU mapping and its acquired backing pages
  retain the mapped allocation even after the last guest PRIME fd
  closes. The 128-allocation / 256 MiB container budget (32 MiB per
  allocation) is released only when the final backing mapping is gone.
  The provider owns one native descriptor and no renderer context.
- `VirtualGpuFence` and `VirtualGpuSyncFile` own the backend-neutral
  readiness, sync-file inode, poll, merge, info and signal-authority
  semantics. A guest-created release fence can only be signaled via an
  fd for that signalable inode; merged/exported sync-files convey
  observation, not signal permission. Legacy Venus completions use a
  distinct retained timeline identity and ring, not a reused numeric
  context id. Both old and new device nodes accept the existing
  0xb7 fence creation/signal calls.
- Wayland's linear dmabuf path and the native GPU compositor accept
  `LinearPrimeScanoutBuffer` for either provider, still requiring
  explicit acquire synchronization. The original Venus subtype and
  legacy PRIME/GEM path remain, including legacy renderer-owned
  references and labels. The VirGL texture path remains separately
  typed and unchanged in dispatch. It is not an independent backing
  provider. No ANGLE/WebGPU fd is reinterpreted here.
- The direct profile of `gralloc.podish` (patch 0009) queries the same
  stock Vulkan linear layout, allocates on `/dev/podish-gpu`, closes
  its allocator control fd, and emits the same PGR1 one-fd/eight-int
  native handle. Non-direct gralloc still uses the legacy Venus
  allocator. HWC prefers `/dev/podish-gpu` for its release fences
  and falls back to `/dev/podish-vulkan` if the new node is absent.

### Versioned independent device ABI (Linux arm64)

`/dev/podish-gpu` is an emulator-local character device (240:3);
all ioctl scalar/structure fields are little endian. The only output
fd is a virtual typed PRIME or sync-file fd, never a Darwin fd.

| Request | Payload / behavior |
| --- | --- |
| `0x8004b800` | output u32 version = 1 |
| `0x8004b802` | output u32 host page alignment (16 KiB on tested Apple Silicon) |
| `0xc010b801` | in/out 16 bytes: u64 aligned size, u32 flags=0, i32 fd=-1 input; output CLOEXEC RW PRIME fd. Invalid flags/range/alignment/access rejected; quota failure returns ENOMEM; copyout failure closes the newly allocated fd. |
| `0x8004b701`, `0x4004b702` | output/input i32 virtual release fence fd, legacy-compatible HWC ABI |

Independent PRIME supports bounded mmap and the explicit-sync
`DMA_BUF_IOCTL_IMPORT_SYNC_FILE` / `EXPORT_SYNC_FILE` pair over
typed neutral completions. Pending imported fences are merged. For
coherent shared pages, `DMA_BUF_IOCTL_SYNC` validates flags and returns
EBUSY if a pending imported fence needs waiting (poll first); it
does not block the emulator syscall owner. This is an explicit-sync
profile, not a complete Linux implicit DMA-reservation implementation.
GPU ownership is still the existing Android acquire/ready release
contract; an imported sync-file does not by itself grant GPU access.
Direct Vulkan's queue release waits for real GPU completion as before;
pending native-buffer acquire remains unsupported. Wayland can wait
for a pending virtual fence without blocking the guest scheduler.

### Runtime independence versus package linkage

Headless CLI runs need no `--venus-renderer`: they load the chosen
ordinary native driver (MoltenVK or KosmicKrisp) directly. The probes
require that both `/dev/podish-vulkan` and `/dev/dri/renderD129` are
absent. For the existing GPU compositor, still pass
`--venus-renderer PATH` to select the Diligent compositor module in
PodishVenus.framework, but set `PODISH_VENUS_PROTOCOL=0` together with
the explicit native-buffer opt-in. When the runtime has no already
provided `GuestVulkan` object, this skips Venus protocol renderer
initialization while preserving compositor framework selection.
This is not an attempt to uninitialize a host-supplied renderer or
remove the package linkage. Default unset environment keeps the
existing Venus behavior.

The next stage should keep the same backing/lease contract while
adding an internal optimal color attachment image plus actual native
release-copy, then independently implement pending native acquire
and asynchronous submission scheduling. Full ANativeWindow
vkCreateSwapchainKHR, SurfaceFlinger boot/game coverage, cross-backend
implicit synchronization, zero GPU copy, and framework splitting
are not claimed here. A future Linux ICD personality can reuse the
typed backing, fence and host WSI resource translation, but needs its
own Linux loader/WSI ABI and native buffer integration.

### Stage 7b verification (2026-12-05, Apple M5 Max)

The following were run from the independent worktree, using real
Bionic, actual packaged KosmicKrisp and MoltenVK 1.4.1. Managed
Native/SMP/Wasm rebuilt against existing emulator native artifacts;
not a fresh fibercpu compilation.

| Check | Result |
| --- | --- |
| Headless independent native-buffer probe | Both drivers × Native/SMP PASS, absent Venus devices, 1024 red then green pixels from GPU optimal-to-linear copies |
| Allocator lifetime | Both drivers × Native/SMP PASS; invalid size/alignment/flags/fd rejected; 128-slot quota, zero initialization, VMA retains accounting after fd close, unmap restores slot |
| Neutral fence ABI | Both drivers × Native/SMP PASS; pending merged completions, PRIME import/export, poll and EBUSY, exported/merged fd cannot signal |
| SMP lifetime | Four concurrent Bionic producers per driver, abandoned owner after fd close, unique leases, no duplicate producer |
| Actual stock loader + newly built gralloc | Both drivers × Native/SMP PASS; PGR1 private native import, real GPU clear 1024 magenta pixels, stock triangle 288 red / 736 blue, 4096-byte fenced transfer |
| Presentation without Venus protocol | Both native producers, separate KosmicKrisp/Diligent compositor: two buffers, three actual GPU compositions each, first merged pending acquire gate, retire/reacquire; no CPU mapping of frame pixels. Logs explicitly report protocol disabled and no protocol initialization |
| Legacy compatibility | Old Venus PRIME provider still imports on both drivers × Native/SMP; legacy original libsync merge/pending Wayland presentation/retirement PASS; old Venus UAPI + missing direct driver fallback PASS |
| Old stock loader, extension opt-in off | Both drivers Native PASS; stock device, draw and fenced transfer |
| Old Vulkan data plane | Eight dual-driver × Native/SMP × token/HAL real draw/compute/transfer/sync runs PASS |
| Native Core | 2452 passed, 1 skipped, 0 failed |
| Native/SMP CLI build, Native publish, Wasm AArch64 1.5m publish | PASS |
| Compiler-free generation | 9/9 tests, Python/shell-only GenerateGraphicsBridge PASS |
| ANGLE | Generated and legacy i386 GLES 3 probe PASS; Chrome real generated Bionic GLES3/WebGPU and legacy EGL two GPU-only frames PASS; 540×320 canvas center red, generated background (32,64,128), legacy blue |

VirGL's existing separate texture provider/dispatch was preserved;
a fresh host-Zink/VirGL rendering setup was not available for this
acceptance. Actual old Venus Wayland and libsync paths were tested.

Reproduce headless independent with `PODISH_VK_NATIVE_BUFFER=1`
and `tests/vulkan/run-direct-bridge.sh` (no renderer parameter).
Use `PODISH_VK_LEGACY_BACKING=1 PODISH_VK_VENUS_RENDERER=...` to
exercise the old backing provider intentionally. Use
`PODISH_VK_SMP=1` with the SMP CLI. Build gralloc with
`android/build-gralloc-hal.sh` and run
`tests/vulkan/run-android-vulkan-loader.sh` with the above stock
options, omitting the former Venus renderer variable. The presentation
runner sets the no-protocol profile internally and still requires
the compositor framework path. The original
`tests/android/wayland-fence-probe.c` checks legacy libsync and
a pending acquire fence.

Local acceptance logs:
`/tmp/stage7b-{independent,legacy,stock,data}-*.log`,
`/tmp/stage7b-present-{kk,molten}.log`,
`/tmp/stage7b-present-engine-{kk,molten}.log`,
`/tmp/stage7b-stock-default-*.log`,
`/tmp/stage7b-old-wayland-fence.log`,
`/tmp/stage7b-{allocator-build3,smp-build,final-build,publish,wasm-publish,core,generator,python-only,gralloc-build}.log`,
`/tmp/stage7b-{generated-gles,legacy-gles,venus,venus-fallback}.log`,
`/tmp/stage7b-browser-{generated,legacy}.log` and corresponding
`/tmp/stage7b-{generated,legacy}-gles.png`.
