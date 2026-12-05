# Native Vulkan offscreen graphics (experimental)

This fourth stage builds on the [headless transfer slice](direct-vulkan-data-plane.md).
It remains opt-in and does not implement an Android loader, HAL or WSI.

## Image/clear/readback slice

The original 64-byte ioctl ABI remains unchanged for signatures with up to
six arguments. The same table-driven generator adds a 96-byte request
`0xc0605056` for up to ten arguments: words 0–7 are unchanged, words 8–11
hold arguments 7–10 (two register arguments and two AAPCS64 stack arguments).
The generated host table rejects the wrong frame size for an opcode. The
ordinary Vulkan API functions remain thin ELF thunks.

The supported image is 2D, optimal-tiled R8G8B8A8_UNORM, one mip/layer/sample,
exclusive sharing, at most 1024×1024, with transfer source/destination and/or
color attachment usage. Format and image format query results are restricted
to this subset and checked against the actual driver. Memory requirements
are obtained from the driver; bind uses one exclusive, unmappable allocation
at offset zero. An allocation used by an image cannot subsequently be mapped
or bound to a buffer. Outstanding bindings prevent explicit free. This
avoids buffer-image alias/granularity concerns and never exposes native image
storage pages as guest addresses.

The barrier path accepts a single whole-image color barrier, no other barrier
arrays, no ownership transfer and precisely checked stage/access pairs for
UNDEFINED, TRANSFER_DST_OPTIMAL, TRANSFER_SRC_OPTIMAL and
COLOR_ATTACHMENT_OPTIMAL. Each recording tracks initial and resulting image
layout and whether contents have been defined; submit rechecks current state
and ownership before executing, and commits layout after successful native
queue completion. Undefined contents cannot be copied back. Clear accepts
finite normalized RGBA values, and image-to-buffer copy accepts one whole
image, tightly packed, bounded to a validated transfer-destination buffer.
Existing coherent/noncoherent staging rules apply to readback. Resource
release invalidates recorded commands; close drops pools before images and
memory. Image and command counts are bounded.

### Acceptance: 2026-12-05

On Apple M5 Max, Android 13 Bionic explicitly loaded the compiler-free ELF
and exercised both MoltenVK and packaged KosmicKrisp. The probe created and
bound an optimal image, performed native clear and two layout transitions,
copied the image to a mapped buffer, and verified all 1024 RGBA pixels. It
also copied the same image in a separate submit, rejected unsupported format,
illegal create/memory binding and barrier parameters, and checked stale
commands and lifetime cleanup. Four-vCPU / four-thread runs passed with a
live image/pool/mapping abandoned on descriptor close. Existing transfer
probe and owner gate run alongside the image probe.

```sh
PODISH_VK_IMAGE=1 tests/vulkan/run-direct-bridge.sh \
  /path/to/Podish.Cli.dll /path/to/android13-rootfs /path/to/host/vulkan/library /path/to/Vulkan-Headers/include
```

Use `PODISH_VK_SMP=1` with an SMP-enabled CLI. Native code is rebuilt against
existing baseline emulator artifacts (`FiberishSkipNativeBuild=true`).

## Graphics pipeline and draw slice

The unified inventory now exports 64 Vulkan entry points including
instance/device resolvers: opcodes 47–62 add image view, shader module,
render pass, framebuffer, pipeline layout, graphics pipeline creation and
destruction, plus begin/end render pass, bind pipeline and draw. These are
ordinary core API calls, not a special host-side triangle command. C# reads
all nested guest structures, validates a restricted subset, and builds
host-owned LP64 structures for the real native driver. No pointer-bearing
guest structure is forwarded as-is. Native functions are resolved from the
trusted host library with fixed names.

The intentionally small graphics contract is:

- A bound, single-layer 2D RGBA8 color attachment, identity swizzles, one
  view; one render-pass attachment with CLEAR/STORE and one inline graphics
  subpass. The framebuffer matches the entire image. Initial/final layout
  is COLOR_ATTACHMENT_OPTIMAL. Use explicit whole-image barriers before
  and after the pass. The clear covers every pixel, so the image contents
  are defined even if no draw occurs.
- Shader module creation accepts **only the two exact, reviewed SPIR-V 1.0
  binaries** in `tests/vulkan/shaders/triangle-spirv.h`, via SHA-256 of a
  bounded guest snapshot. They contain a descriptor-free vertex shader
  using `gl_VertexIndex` and a red fragment shader. The GLSL sources are
  in the same directory. `glslangValidator --target-env vulkan1.0 -V -Os`
  produced these fixtures and `spirv-val --target-env vulkan1.0` accepted
  both. Both drivers actually create/compile shader modules and a native
  pipeline. This is not support for arbitrary guest SPIR-V. General shader
  validation and a larger well-defined safe feature subset are later work.
  The guest ELF build and test executable don't need a shader compiler.
- Empty pipeline layout; one graphics pipeline without cache, derivatives,
  specializations, dynamic state, descriptors, vertex buffers, tessellation,
  depth/stencil, multisampling or blending. Exactly the vertex/fragment
  stages in that order, `main`, triangle list, static positive viewport and
  scissor matching the full framebuffer, filled polygons, no culling,
  RGBA writes. The bridge rejects other pipeline shapes.
- `vkCmdDraw(3,1,0,0)` only, inside the compatible active render pass
  after a matching pipeline bind. The three vertices are supplied by the
  actual vertex shader; no CPU rasterization or software pixel synthesis.
  The fragment shader executes on the real host graphics pipeline.
  One pass per image per recording, bounded graphics/image operation
  count, no transfer commands inside a pass. A rejected void command
  poisons the recording, and end/submit reject it until reset.
- At most 32 graphics objects per device. All use typed tokens in the
  owner session/device. A view retains an image; framebuffer retains its
  render pass/view; pipeline retains its render pass/layout. Explicit
  destruction with live descendants is rejected conservatively (even
  where broader Vulkan lifetime rules would permit it). Shader modules
  can be destroyed after pipeline creation. Destroying tracked objects
  invalidates referencing commands; submit rechecks dependencies and
  layout. Device teardown destroys command pools, pipelines, framebuffers,
  layouts/shaders, render passes, views, images, buffers, then allocations,
  device and instance. The third-stage pending-wait fail-safe still applies.

### Actual GPU acceptance: 2026-12-05

The actual Bionic guest loader opens the generated ELF explicitly. The
probe performs clear and image-to-buffer copy, then clears to blue as part
of a render pass, creates the real graphics pipeline from guest SPIR-V,
issues a draw and copies the image to a readback buffer. Both MoltenVK and
KosmicKrisp on the Apple M5 Max produced **288 red pixels and 736 blue
pixels** in the 32×32 RGBA8 image. All 1024 pixels must be opaque red or
blue; the center, corner, red area, and triangle interior/exterior (with
edge tolerance) are checked. No software rendering fallback is used.

```text
PASS: real GPU optimal RGBA image clear, layout transitions, and all 1024 pixel readbacks
GPU triangle pixels: red=0288 blue=0736
PASS: real GPU triangle draw; red center, blue background, all 1024 pixels classified and geometry checked
PASS: real Vulkan GPU copy 1024 bytes, GPU fill/copy 4096 bytes, mapped readback and lifetime checks
PASS: SMP fixture abandons live image, native graphics descendants and readback mapping
PASS: SMP abandoned descriptor cleans live command pool, bound memory and mapping
PASS: 4 concurrent independent Vulkan GPU data-plane lifetimes
```

Reproduction (same test-only Clang/LLD, Bionic and public headers as stage 3):

```sh
PODISH_VK_DRAW=1 tests/vulkan/run-direct-bridge.sh \
  /path/to/Podish.Cli.dll /path/to/android13-rootfs /path/to/host/vulkan/library /path/to/Vulkan-Headers/include
PODISH_VK_DRAW=1 PODISH_VK_SMP=1 tests/vulkan/run-direct-bridge.sh \
  /path/to/aarch64-smp/Podish.Cli.dll /path/to/android13-rootfs /path/to/host/vulkan/library /path/to/Vulkan-Headers/include
```

| Check | Result |
| --- | --- |
| Bionic image clear and triangle, MoltenVK and KosmicKrisp | PASS (exact pixel counts above for both) |
| Bionic 4-vCPU / 4 pthreads, both drivers | PASS; abandoned descriptor with live image, view/framebuffer/pipeline, command pool and mapped readback is cleaned |
| Owner/process, cross-device image and view, wrong kind/stale handles, old-layout submit, wrong shader/pipeline/command parameters | PASS; driver dispatch rejects invalid inputs, guest recovers by reset |
| Earlier Bionic transfer, image-only, 32 independent instance/buffer and shared-device SMP lifetimes, both drivers | PASS |
| Native Core | PASS; 2452 passed, 1 skipped, 0 failed on isolated rerun (first concurrent run stalled and was stopped) |
| Native i386 generated/legacy GLES 3.0 | PASS |
| Venus UAPI with direct Vulkan configured / failed library load | PASS |
| Wasm Release publish, actual Chrome generated/legacy WebGPU ANGLE | PASS; generated Bionic GLES3 draw and legacy EGL 2 GPU-only frames; 540×320 canvas center red, background (32,64,128) generated / blue legacy |
| Python-only generation, deterministic ELF/C# and structural checks | PASS; six Python tests, including long AAPCS64 frame, SPIR-V fixture digests, and both GLES architectures |

Builds used preliminary .NET 12 SDK and existing baseline emulator artifacts
(`FiberishSkipNativeBuild=true`); no newly compiled fibercpu is claimed.
`GenerateGraphicsBridge` MSBuild target succeeded with PATH containing
only Python and sh. The guest Vulkan ELF is AArch64 ELF64 LE DYN, 64 function
exports, no imports/relocations; deterministic SHA-256:
`0492d595a6c6633b015d07ee23950e060b10b835acda21fa637af37c67071cc1`.

The test hardware exposes coherent host-visible staging memory; the
previously documented noncoherent native execution gap remains. No forced
driver wait failure injection or complete Vulkan conformance is claimed.

## Android 13 loader/HAL and minimal game gap (inspection, not implemented)

Inspection used the actual extracted Android 13 image, not assumptions
about what Vulkan applications might call:

- `/system/lib64/libvulkan.so` (SHA-256
  `a6cb16bad93f4fbd7c5a2346a9d490a57a6cf92d309900fb0b405b232e2c0546`)
  has 232 `vk*` function exports (`llvm-readelf --dyn-syms`). All 64
  bridge names appear, leaving 168 other loader exports; this is a symbol
  comparison, **not** 64 fully compatible API operations or 168 mandatory
  operations for one game. The loader's strings include checks for
  dispatchable object magic, HAL ID, HAL open, missing device functions
  and the Android native buffer hooks.
- The rootfs `vendor/lib64/hw/vulkan.virtio.so` (SHA-256
  `33e209c0c923e67a16c95cf04f53a34f6047bd82ee43d1ba4967b1da1c0078b2`)
  exposes `HMI` as a 248-byte object, as does the repository's separately
  built Mesa 26.2.7 guest Venus HAL. The actual local Mesa 26.2.7 source
  `src/vulkan/runtime/vk_android.c` constructs a `hwvulkan_module_t` and
  returns `hwvulkan_device_t` with extension enumeration, CreateInstance
  and GetInstanceProcAddr; `vk_object.h`/`vk_object.c` put loader data and
  loader magic at the beginning of guest dispatchable objects. A direct
  bridge handle is currently an integer token containing a descriptor,
  not a guest pointer to such an object. **Merely renaming the ELF to a
  Vulkan HAL library would not work.** A future guest HAL adapter must
  provide the HMI/open/close ABI and valid dispatchable guest wrappers for
  instance, physical device, logical device, queue and command buffer,
  using ordinary guest memory and keeping native handles in C# only.
- The existing ReDroid selection patch selects `vulkan.podish.so` only
  when the existing Venus transport `/dev/podish-vulkan` and HAL are
  available. Our experimental path uses `/dev/podish-vulkan-direct` and
  doesn't modify that selection. The probe is an explicit `dlopen`, not
  an Android standard-loader integration test.

For a conventional Android surface + visibly presented triangle/game:

| Area | Missing or still restricted functions / extensions |
| --- | --- |
| Standard loader core dispatch | A valid HAL/dispatch ABI; complete Vulkan 1.0 dispatch table, including `vkEnumerateDeviceLayerProperties`; `vkGetPhysicalDeviceProperties2` / Features2 / MemoryProperties2 / QueueFamilyProperties2 and format queries for Vulkan 1.1 or `VK_KHR_get_physical_device_properties2` consumers. API version must not overstate capabilities. |
| Ordinary game vertex/uniform/texture data | `vkCmdBindVertexBuffers`, `vkCmdBindIndexBuffer`, `vkCmdDrawIndexed`, `vkCmdDrawIndirect`, `vkCmdPushConstants`, `vkCreateDescriptorSetLayout`, `vkCreateDescriptorPool`, `vkAllocateDescriptorSets`, `vkUpdateDescriptorSets`, `vkCmdBindDescriptorSets`, `vkCreateSampler`, `vkCmdCopyBufferToImage`, `vkCmdCopyImage`, `vkCmdBlitImage`, `vkGetImageSubresourceLayout`; arbitrary reviewed shader subset and multiple formats, mips, attachments, depth, blending, viewport/scissor and resource transitions. |
| Typical pipeline and resource creation | `vkCreatePipelineCache`, `vkGetPipelineCacheData`, `vkMergePipelineCaches`, `vkGetRenderAreaGranularity`, `vkCmdSetViewport`, `vkCmdSetScissor`, `vkGetImageMemoryRequirements2`, `vkBindImageMemory2` / `VK_KHR_bind_memory2`, dedicated allocation/external memory negotiation; broader valid core states and limits. |
| App synchronization | `vkCreateFence`, `vkDestroyFence`, `vkWaitForFences`, `vkResetFences`, `vkGetFenceStatus`, `vkCreateSemaphore`, `vkDestroySemaphore`; multi-command submit, semaphore/fence waits/signals, asynchronous execution and lifecycle, later timeline/API 1.2 if advertised. |
| Public Android WSI | `VK_KHR_surface`, `VK_KHR_android_surface`, `VK_KHR_swapchain`; `vkCreateAndroidSurfaceKHR`, `vkDestroySurfaceKHR`, `vkGetPhysicalDeviceSurfaceSupportKHR`, SurfaceCapabilities/Formats/PresentModes, `vkCreateSwapchainKHR`, `vkDestroySwapchainKHR`, `vkGetSwapchainImagesKHR`, `vkAcquireNextImageKHR`, `vkQueuePresentKHR` (and newer variants only if advertised). In Android the loader implements WSI in collaboration with the following private HAL hooks. |
| Android private native buffer | `VK_ANDROID_native_buffer` HAL contract: at least one of `vkGetSwapchainGrallocUsageANDROID`/`vkGetSwapchainGrallocUsage2ANDROID`, plus `vkAcquireImageANDROID`, `vkQueueSignalReleaseImageANDROID`; Android native handle/gralloc image layout, ownership and sync-file fencing. These exact names and missing-hook errors appear in the actual loader. |
| AHardwareBuffer / display integration | `VK_ANDROID_external_memory_android_hardware_buffer`, `vkGetAndroidHardwareBufferPropertiesANDROID`, `vkGetMemoryAndroidHardwareBufferANDROID`, external image/memory import/bind/export, dedicated allocation, `VK_EXT_queue_family_foreign`, external fence and semaphore sync-FD semantics. Existing Mesa's `vn_physical_device.c` advertises native-buffer/AHB support conditional on renderer external memory, DRM modifier and foreign queue support; `vk_android.c` translates gralloc usage and imports/exports native fence FDs, including acquisition ownership. Integrate the actual gralloc/HWC/Wayland path rather than forwarding arbitrary guest native handles or host pointers. |

For audit completeness, the local Mesa registry's Vulkan 1.0 base,
compute and graphics command groups contain 137 entry points; 63 names are
implemented in this restricted bridge (the 64th is 1.1's instance version
query). The remaining **74 core names** include the following, even for
features not enabled in a particular application:

- Base (25): `vkCmdBeginQuery`, `vkCmdCopyBufferToImage`, `vkCmdCopyImage`,
  `vkCmdCopyQueryPoolResults`, `vkCmdEndQuery`, `vkCmdExecuteCommands`,
  `vkCmdResetQueryPool`, `vkCmdUpdateBuffer`, `vkCmdWriteTimestamp`,
  `vkCreateFence`, `vkCreateQueryPool`, `vkCreateSemaphore`, `vkDestroyFence`,
  `vkDestroyQueryPool`, `vkDestroySemaphore`, `vkEnumerateDeviceLayerProperties`,
  `vkGetDeviceMemoryCommitment`, `vkGetFenceStatus`, `vkGetImageSparseMemoryRequirements`,
  `vkGetImageSubresourceLayout`, `vkGetPhysicalDeviceSparseImageFormatProperties`,
  `vkGetQueryPoolResults`, `vkQueueBindSparse`, `vkResetFences`, `vkWaitForFences`.
- Compute (29): `vkAllocateDescriptorSets`, `vkCmdBindDescriptorSets`,
  `vkCmdDispatch`, `vkCmdDispatchIndirect`, `vkCmdPushConstants`, `vkCmdResetEvent`,
  `vkCmdSetEvent`, `vkCmdWaitEvents`, `vkCreateBufferView`, `vkCreateComputePipelines`,
  `vkCreateDescriptorPool`, `vkCreateDescriptorSetLayout`, `vkCreateEvent`,
  `vkCreatePipelineCache`, `vkCreateSampler`, `vkDestroyBufferView`,
  `vkDestroyDescriptorPool`, `vkDestroyDescriptorSetLayout`, `vkDestroyEvent`,
  `vkDestroyPipelineCache`, `vkDestroySampler`, `vkFreeDescriptorSets`,
  `vkGetEventStatus`, `vkGetPipelineCacheData`, `vkMergePipelineCaches`,
  `vkResetDescriptorPool`, `vkResetEvent`, `vkSetEvent`, `vkUpdateDescriptorSets`.
- Graphics (20): `vkCmdBindIndexBuffer`, `vkCmdBindVertexBuffers`,
  `vkCmdBlitImage`, `vkCmdClearAttachments`, `vkCmdClearDepthStencilImage`,
  `vkCmdDrawIndexed`, `vkCmdDrawIndexedIndirect`, `vkCmdDrawIndirect`,
  `vkCmdNextSubpass`, `vkCmdResolveImage`, `vkCmdSetBlendConstants`,
  `vkCmdSetDepthBias`, `vkCmdSetDepthBounds`, `vkCmdSetLineWidth`, `vkCmdSetScissor`,
  `vkCmdSetStencilCompareMask`, `vkCmdSetStencilReference`, `vkCmdSetStencilWriteMask`,
  `vkCmdSetViewport`, `vkGetRenderAreaGranularity`.

This list is a prioritization/compatibility gap, not a suggestion to provide
no-op stubs. Even supported names still have strict prototype bounds. No
standard Android Vulkan loader, game, WSI/swapchain, AHB/HWC presentation,
zero-copy driver memory, arbitrary SPIR-V, general asynchronous sync or
performance improvement is claimed. The safe default remains Venus, and
Wasm still uses WebGPU ANGLE.
