# Direct Vulkan: core device dispatch, stage 6a

Latest update: [stage 6b](#stage-6b-transfer-resource-views-descriptor-objects-15-more-operations) adds 15 operations; 32 required device procs remain.

Status: experimental opt-in token and Android HAL personalities, **not a
complete Vulkan 1.0 implementation or a working stock Android device dispatch**.
The stock Android 13 loader now has 47 missing mandatory device procedures
(previously 71). This slice adds 24 real operations, not placeholder stubs.
Instance/physical discovery and failed device creation cleanup continue to
work through that actual stock loader. Venus and WebGPU ANGLE defaults are
unchanged.

## Registry and ABI

`graphics/bridge/vulkan_registry.json` is a compact checked-in signature
inventory of the 137 Vulkan 1.0 core commands (not Vulkan SC), plus
`vkEnumerateInstanceVersion`. Regenerate only when reviewing a registry
update:

```sh
python3 graphics/bridge/update_vulkan_registry.py /path/to/Vulkan-Headers/registry/vk.xml
```

It requires the exact Vulkan-Headers revision
`6802bb4733b63ed5efd3adb308a6c885ef180ea1` already pinned by the KosmicKrisp
build, XML SHA256
`55ec60950cfb18c3575dcf5fd52741b2bb70eb1e466408f803a91049973ee6fb`.
Source copyright 2015–2026 The Khronos Group Inc., Apache-2.0 OR MIT.
Normal builds never read the external XML, vendor headers, or a compiler.
The reviewed forwarding policy in `abi.py` supplies only the wire opcode,
descriptor lifetime and resolution scope; argument count and first
dispatchable type derive from the registry. The generator rejects by-value
FP or >10-argument commands until the appropriate register/stack wire ABI
is added. No unsupported registry entry becomes an export automatically.
The registry-only commit reproduces the exact prior token and HAL ELF bytes
(SHA256 `844bdbe79ece3a394993232b44577713494abc630dac85881b5f9860bdf10cd5`,
`8329a2edf115cf607b3db79782272f95138e68d7bec053bfa704851978832f92`).
All new entries use the existing compact or extended AAPCS64 frames.

## Implemented subset and boundaries

- Fences: real native creation (including initially signaled), destruction,
  reset, status, and waits. Batches up to 8, unique typed handles. Host
  status proves already satisfied all/any waits; actual native waits for
  unsatisfied conditions with timeout <= 100 ms, including timeout zero.
  Longer unsatisfied waits are outside the slice and rejected, not reported
  as successful or prematurely timed out. This keeps the synchronous
  emulator lifetime gate bounded and avoids deadlock awaiting future guest
  submit calls. A fully asynchronous queue/guest-wait mechanism is needed
  for general valid long waits. The guest-visible rejection is the bridge's
  explicit restricted-API error, not a claim that the core spec disallows
  these waits. On MoltenVK, calling an infinite native wait-any with one
  initially signaled fence and a second unsignaled one hung in the first
  probe; checking actual individual native status first gives the correct
  immediately satisfied condition.
- Binary semaphores: creation/destruction, native submit with bounded wait
  and signal arrays (up to 8 each), optional native fence. The host translates
  every token, snapshots stage masks and rejects duplicate, foreign,
  wrong-kind or stale objects. Only completed earlier signals may be
  consumed, only currently unsignaled semaphores signaled, no same-submit
  wait+signal of one object. Accepted wait stages: top, transfer and
  all-commands (or combinations). No timeline/external semaphore or
  pNext/import. One submit info with one primary command buffer remains
  the current scope. The actual GPU queue is waited idle before returning;
  semaphore and query state commits only when completion is proven, then
  coherent staging readback runs as before. Pending/failed device wait keeps
  the device quarantined rather than releasing native pending resources.
- Host events: create/destroy, get status, host set/reset are all genuine
  native calls. GPU event commands remain deferred; cannot permit a GPU
  command to wait for a later host event under the synchronous gate.
- Timestamp query pools: native create/destroy/get results,
  `vkCmdResetQueryPool`, `vkCmdWriteTimestamp`. Only selected families
  with nonzero native timestampValidBits, up to 64 queries per pool, 64
  recorded query actions per command, graphics/compute family and
  top/transfer/bottom timestamp stages outside render passes. Explicit
  reset before write checked at submit (including previous completed
  reset). Native query results support 32/64-bit, availability, WAIT only
  when known available, bounded aligned output and stride (4 KiB).
  Driver NOT_READY is preserved; unavailable slots and stride padding are
  not fabricated. Uninitialized results and unsupported flags/types are
  rejected. Query pool destruction invalidates any recording using it.
  Occlusion/pipeline statistics and query-copy GPU command remain deferred.
- Pipeline cache: real empty native creation, destruction, data size
  query, bounded export (1 MiB, actual INCOMPLETE when capacity insufficient),
  merge of up to 8 unique cache handles, and passing a typed native cache
  into real graphics pipeline creation. Cache can be destroyed after
  pipeline creation. Arbitrary guest-supplied binary cache import is
  deliberately not implemented: never deserialize untrusted opaque
  driver-specific storage. This is not a claim of general pipeline-cache
  persistence across processes.
- Sampler: genuine core native sampler creation/destruction, normalized
  coordinates, nearest/linear filters, core repeat/mirror/clamp modes,
  valid compare and border enums, finite nonnegative ordered LOD with
  bias zero, no anisotropy or extension flags/structures. Not yet usable
  by a shader through descriptors; creation is a real native object
  rather than a fabricated token. Render area granularity returns the
  actual native extent for the typed render-pass object.

The existing owner/descriptor/arena identity and global lifetime gate
cover all new calls. Sync objects have a separate per-device typed token
map (max 64 combined); caches/samplers share the graphics-object quota.
No native handles/function pointers or guest-controlled host addresses are
used as guest tokens. Query results use a bounded local snapshot; cache
data uses one bounded cleared rented buffer. Device teardown proves
completion, destroys command pools before sync and graphics objects, then
memory/device; create failure or output-copy failure rolls back the real
native object. Guest memory addresses are accessed only through the existing
checked task read/write path. The new query calls accept only explicit
structures, not arbitrary pointers retained by the native driver.

The current feature advertisement stays all-zero, not the native driver's
optional features. API version, descriptor and extension policy unchanged.
A Vulkan 1.0 device must still implement the complete mandatory core
dispatch table even with every optional feature disabled; all unsupported
entry points below remain absent, never silently successful.

## Remaining stock loader gate (47)

Derived from actual Android 13 loader diagnostics, not a heuristic list.
The following groups partition the full remaining list and sequence the
implementation:

| Group | Remaining core entry points | Required work / feature caveat |
|---|---|---|
| Allocation/sparse (2) | `vkGetDeviceMemoryCommitment`, `vkQueueBindSparse` | Commitment is valid for lazily allocated memory, currently rejected by allocation policy. Sparse flags, queue support, features and sparse resources are not enabled; don't return fabricated success or commitment. Need spec-correct domain/feature handling, including legal empty sparse queue operations where applicable. |
| Views/layout (3) | `vkCreateBufferView`, `vkDestroyBufferView`, `vkGetImageSubresourceLayout` | Native format feature/alignment/texel-buffer bounds; typed buffer-view references. Ordinary core linear image layout query requires a linear image creation/binding path; current optimal-only RGBA image does not permit that query. |
| Descriptors (8) | `vkCreateDescriptorSetLayout`, `vkDestroyDescriptorSetLayout`, `vkCreateDescriptorPool`, `vkDestroyDescriptorPool`, `vkResetDescriptorPool`, `vkAllocateDescriptorSets`, `vkFreeDescriptorSets`, `vkUpdateDescriptorSets` | Implement native typed set/pool/layout ownership, reset/free quotas, writes/copies with bounded translated nested arrays. Support resource ranges and image/sampler lifetimes; extend pipeline layout/shader reflection before use. |
| Vertex/index/descriptor binding and draw (6) | `vkCmdBindDescriptorSets`, `vkCmdBindIndexBuffer`, `vkCmdBindVertexBuffers`, `vkCmdDrawIndexed`, `vkCmdDrawIndirect`, `vkCmdDrawIndexedIndirect` | Need validated shader interface and vertex/index binding state; validate actual index/indirect GPU-visible data or support robust bounded resource interface. Multi-draw/first-instance optional features disabled; single indirect draws are still core. |
| Dynamic state (9) | `vkCmdSetViewport`, `vkCmdSetScissor`, `vkCmdSetLineWidth`, `vkCmdSetDepthBias`, `vkCmdSetBlendConstants`, `vkCmdSetDepthBounds`, `vkCmdSetStencilCompareMask`, `vkCmdSetStencilWriteMask`, `vkCmdSetStencilReference` | Implement native dynamic-state encoding and pipeline state validation. By-value float args require AAPCS64 FP register handling from registry. Wide lines, depth bounds, bias clamp remain disabled; ordinary width=1 and permitted core behavior are not optional. |
| Compute (3) | `vkCreateComputePipelines`, `vkCmdDispatch`, `vkCmdDispatchIndirect` | Native compute queue, validated SPIR-V compute execution limits, resource bindings and shader memory safety; core compute not optional on compute-capable queue. |
| Image/buffer transfers and clears (7) | `vkCmdCopyImage`, `vkCmdBlitImage`, `vkCmdCopyBufferToImage`, `vkCmdUpdateBuffer`, `vkCmdClearDepthStencilImage`, `vkCmdClearAttachments`, `vkCmdResolveImage` | Start with validated transfer RGBA image/buffer regions and update data snapshot. Blit format support, depth/stencil, subpass attachment and multisample resolve each need real supported resources/format checks. |
| GPU synchronization and queries (6) | `vkCmdSetEvent`, `vkCmdResetEvent`, `vkCmdWaitEvents`, `vkCmdBeginQuery`, `vkCmdEndQuery`, `vkCmdCopyQueryPoolResults` | Event wait requires bounded ordered event/barrier state, avoid deadlock with host gate. WaitEvents has 11 args/new frame size. Basic occlusion query is core even without precise occlusion/statistics features; query result copies need native resource range and availability validation. |
| Push constants, subpasses, secondary buffers (3) | `vkCmdPushConstants`, `vkCmdNextSubpass`, `vkCmdExecuteCommands` | Extend pipeline-layout ranges, validated shader interfaces, render pass/subpass state machine, secondary command inheritance/ownership/resource graph. |

Count: 2+3+8+6+9+3+7+6+3 = 47. Continue with transfer and resource views,
then descriptor/layout + shader and binding support, then remaining
command/feature work in independently tested commits. Only when all
mandatory device entries have real scoped semantics and invalid inputs
cannot reach native code should the stock `vkCreateDevice` fixture be
expected to succeed. At that point test stock queue/command-buffer
dispatch wrapper writes and real GPU readback, not merely resolver
completion. WSI/native buffers/fences, HWC, broader asynchronous queue
support and full device/feature conformance are separate gates.

## Reproduction

For each real driver (MoltenVK and KosmicKrisp), with the fixed trusted
SPIRV-Tools library configured for shader validation:

```sh
PODISH_VK_SYNC=1 PODISH_VK_DRAW=1 PODISH_VK_HAL_WRAPPERS=1 PODISH_VK_SMP=1 \
  tests/vulkan/run-direct-bridge.sh /path/to/smp/Podish.Cli.dll \
  /path/to/android13-rootfs /path/to/host/vulkan/library /path/to/Vulkan-Headers/include
```

Omit HAL wrappers to test old tokens; omit SMP for single-vCPU build.
The fixture uses actual Bionic linker/runtime, real native GPU driver,
no mock, and a test-only Clang/LLD guest probe. It validates bounded
fences, repeated lifecycle and wrong handles, real event status, native
semaphore signal/consume and 4096-byte fill/readback, GPU timestamp
availability and padding, reset-before-write, query destruction
invalidation, actual cache pipeline creation/merge/export/header and
tiny-capacity INCOMPLETE, sampler and render-area query, plus both
previous shader pixel results and data plane. SMP concurrently creates,
uses and destroys 32 sets of sync objects on one device (4 threads,
8 iterations each), then 4 separate full GPU lifetimes and abandoned
descriptor cleanup with live sync resources.

## Actual verification, Apple M5 Max (2026-12-05)

| Test | Outcome |
|---|---|
| Native Core Release | 2452 pass, 1 existing skip, 0 fail |
| Native CLI and AArch64 SMP CLI Release | Build succeeded, 0 errors (existing native artifacts reused) |
| Generator structural suite | 8/8 pass; registry-only old ELF byte identity above |
| Compiler-free MSBuild GenerateGraphicsBridge | Pass with PATH containing only python3 and sh |
| Real Bionic direct probe, non-SMP | 4/4: MoltenVK + KosmicKrisp, token + HAL |
| Real Bionic direct probe, SMP | 4/4: both drivers, token + HAL, 32 shared-device sync lifetimes and 4 independent GPU lifetimes in every run |
| Real Bionic HMI lifecycle, SMP | 96 opens/closes or abandoned device records, pass |
| Native generated and legacy i386 GLES | Both GLES 3.0 probes pass |
| Venus native UAPI + unavailable direct host library | Both pass; fallback still opens Venus |
| Actual stock Android 13 libvulkan loader | Both drivers: instance/physical enumeration pass, 47 missing dev procs, vkCreateDevice -3, fd cleanup pass; fixture exit 7 (expected blocker) |

Representative actual Bionic output (same result on both real drivers):

```text
PASS: real GPU optimal RGBA image clear, layout transitions, and all 1024 pixel readbacks
PASS: malformed SPIR-V rejected; legal vertex-input/descriptor/Float64/color-location/point-size modules unsupported
PASS: native pipeline cache creation/use/merge/header export and sampler/granularity
PASS: original SPIR-V main/main draw; 288 red, 736 blue pixels (geometry checked)
PASS: alternate SPIR-V vertexAlt/fragmentAlt draw; 128 green, 896 blue pixels (geometry checked)
PASS: 32 shared-device concurrent sync object lifetimes (4 SMP threads)
PASS: real GPU timestamp reset/write/availability/stride and blocking-wait rejection
PASS: native fences, binary semaphore signal/consume and host event status
PASS: fenced GPU fill and semaphore-ordered readback (4096 bytes)
PASS: real Vulkan GPU copy 1024 bytes, GPU fill/copy 4096 bytes, mapped readback and lifetime checks
PASS: SMP abandoned descriptor cleans live command pool, bound memory and mapping
PASS: 4 concurrent independent Vulkan GPU data-plane lifetimes
PASS: HAL dispatch wrappers and nested command handles on real GPU data plane
```

Stock loader:

```text
PASS: stock vkCreateInstance
Apple M5 Max
PASS: stock physical enumeration, properties, loader-written dispatch words and empty sparse format query
[47 missing dev proc diagnostics listed above]
stock vkCreateDevice
-3
BLOCKED: stock logical device creation
PASS: stock failed device dispatch cleanup permits instance destruction and closes fd
```

Raw local logs: `/tmp/stage6-native-core.log`,
`/tmp/stage6-native-*-hal*.log`, `/tmp/stage6-smp-*-hal*.log`,
`/tmp/stage6-stock-*.log`, `/tmp/stage6-hal-lifecycle.log`,
`/tmp/stage6-gles-*.log`, `/tmp/stage6-venus*.log`.

# Stage 6b: transfer, resource views, descriptor objects (15 more operations)

The stage-6a 47-name list above is historical. Actual stock Android loader
diagnostics now contain **32 missing device entry points**, down from 71
at stage 5 and 47 at stage 6a. The new 15 operations are genuine native
Vulkan calls with bounded parameter domains, not resolver-only stubs.
Stock logical device creation still fails, and the HAL remains opt-in.

## Transfer and resource views

- `vkCmdUpdateBuffer`: bound transfer-destination buffer, aligned offset,
  length and guest data, length in 4..65536 bytes. Snapshot guest payload
  into one bounded rented buffer and call the native command; Vulkan
  copies the payload at recording time. No guest pointer is retained.
  Recorded transfer intervals and synchronous submit readback use the
  existing staging and lifetime rules.
- `vkCmdCopyBufferToImage`, `vkCmdCopyImage`, `vkCmdBlitImage`: whole-image
  RGBA8, one mip/layer/sample, one checked region, no aliasing, correct
  transfer layouts, actual bound typed resource ownership. Buffer uploads
  register a read-only staging interval (no invented buffer write).
  Image copy uses same dimensions; nearest blit supports resize, not
  flips, and requires the actual source/destination tiling format features
  and a graphics queue. Existing image-defined/layout state is committed
  only after completed submit. Rejected void calls poison recording.
- `vkCreateBufferView`, `vkDestroyBufferView`: real RGBA8 texel views of
  bound uniform/storage texel buffers, native format-feature check,
  minTexelBufferOffsetAlignment, four-byte texel alignment,
  maxTexelBufferElements and complete range checks, including
  VK_WHOLE_SIZE normalization. A live view keeps its buffer alive.
- `vkGetImageSubresourceLayout`: the native image format query and image
  create path now accept linear RGBA8 transfer-only images when the
  driver supports them. Query only the color aspect, mip/layer zero of
  a linear image, returning actual offset/size/rowPitch/arrayPitch/depthPitch,
  bounded against its native memory requirement. No fake optimal-tile
  layout and no raw guest access to driver image allocation; images
  remain exclusively bound and unmappable under existing policy.
  Format-properties queries advertise only supported actual feature bits.

## Descriptor objects and resource updates

Eight additional operations: `vkCreateDescriptorSetLayout`,
`vkDestroyDescriptorSetLayout`, `vkCreateDescriptorPool`,
`vkDestroyDescriptorPool`, `vkResetDescriptorPool`,
`vkAllocateDescriptorSets`, `vkFreeDescriptorSets`,
`vkUpdateDescriptorSets`.

Separate per-device typed layout/pool/set dictionaries, 16 layouts,
8 pools, 32 live sets. Each pool has at most 8 sets, bounded per-type
capacities (64), and core FREE_DESCRIPTOR_SET_BIT or flags zero.
Layouts allow at most 8 unique bindings (binding index <32), 16 total
slots, at most 4 per type, vertex/fragment stage flags; no immutable
samplers or extension structures. Accepted resource types are uniform/
storage buffer, uniform/storage texel buffer view, sampler, sampled
image and combined image/sampler. Dynamic descriptors, storage images,
input attachments and descriptor indexing remain unsupported.

Allocation validates the entire layout array and pool capacity before
dispatching, reserves tokens/bookkeeping and preflights the guest output.
Native failure leaves no published handles. If later output copying
fails, free the allocated sets for a free-enabled pool; if a no-free pool
cannot free an individual set, unreachable allocations stay charged
against that pool's fixed quota until actual native reset/destroy.
No guest token aliases an orphan. Explicit free validates unique handles,
pool membership and free flag. Reset and destroy implicitly invalidate
all associated sets and release their tracked references.

For update, bounded arrays of `VkWriteDescriptorSet` and
`VkCopyDescriptorSet` (8 each) and the selected typed nested payloads
are copied and validated in host memory before the first native
mutation. A write covers a single declared binding, up to four elements;
buffer usage, actual native alignment/range limits, bound allocation
range and typed owner are checked. Image/view/sampler and texel-view
handles must belong to the very same device. Unused nested pointers are
zeroed, pNext rejected, and the native descriptor info contains only
translated handles and validated scalars. Copies require matching types,
initialized sources, nonoverlapping ranges where required and observe
the earlier writes and copies in order. Only after the real void
`vkUpdateDescriptorSets` returns does host bookkeeping commit the
reference changes; an invalid later write/copy cannot partially mutate
native sets. Resource destruction is conservatively rejected while a
set references the buffer/view/sampler; image and view-parent lifetimes
compose with that rule. Layouts are retained while reachable sets exist.
Device teardown destroys command pools, then descriptor pools and
layouts before referenced graphics/buffers/memory. The existing owner,
HAL arena identity, pending and SMP lifetime gates are unchanged.

The sampled image path accepts optimal RGBA8 sampled usage and real
native image views. A bounded image barrier path supports transfer to
shader-read-only fragment layout; framebuffer creation still requires
color-attachment usage. Native descriptor sets really receive buffer,
image, sampler and texel-view writes and copies. **This is not shader
descriptor consumption:** the current graphics pipeline layout still
has zero set layouts, SPIR-V binding/vertex-input policy is unchanged,
and `vkCmdBindDescriptorSets` is not exported. Before exposing shader
consumption, extend the validated SPIR-V interface and memory safety
policy, layout compatibility, resource use/command references, layout
access synchronization and buffer staging at draw/dispatch. No stub
binding command has been added.

## Actual remaining stock device dispatch (32)

Partitioned from both real Android 13 loader logs:

- Allocation/sparse (2): `vkGetDeviceMemoryCommitment`, `vkQueueBindSparse`.
  Lazy allocations and sparse features still excluded; no fabricated
  query or success.
- Dynamic state (9): `vkCmdSetViewport`, `vkCmdSetScissor`,
  `vkCmdSetLineWidth`, `vkCmdSetDepthBias`, `vkCmdSetBlendConstants`,
  `vkCmdSetDepthBounds`, `vkCmdSetStencilCompareMask`,
  `vkCmdSetStencilWriteMask`, `vkCmdSetStencilReference`.
- Bind/draw (6): `vkCmdBindDescriptorSets`, `vkCmdBindIndexBuffer`,
  `vkCmdBindVertexBuffers`, `vkCmdDrawIndexed`, `vkCmdDrawIndirect`,
  `vkCmdDrawIndexedIndirect`. Real descriptor object groundwork is now
  present, shader and pipeline compatibility/validation still needed.
- Compute (3): `vkCreateComputePipelines`, `vkCmdDispatch`,
  `vkCmdDispatchIndirect`.
- Remaining image/attachment operations (3):
  `vkCmdClearDepthStencilImage`, `vkCmdClearAttachments`, `vkCmdResolveImage`.
  Depth/stencil and multisample resource/pipeline domains not yet supported.
- GPU synchronization/query (6): `vkCmdSetEvent`, `vkCmdResetEvent`,
  `vkCmdWaitEvents`, `vkCmdBeginQuery`, `vkCmdEndQuery`,
  `vkCmdCopyQueryPoolResults`.
- Push constants, subpasses, secondary commands (3): `vkCmdPushConstants`,
  `vkCmdNextSubpass`, `vkCmdExecuteCommands`.

Next gates: actual binding + validated shader resource and vertex/index
interface; dynamic-state support (registry-driven FP AAPCS64 thunk ABI);
remaining recorded operation handling, including long WaitEvents frame
and feature-aware core validation. Stock loader device creation and
real standard-loader queue/command/readback remain the final dispatch
gate; no claim of Android WSI/HWC or full Vulkan conformance.

## Stage 6b actual verification, Apple M5 Max (2026-12-05)

The existing Bionic probe now additionally invokes the above 15 APIs.
Nonuniform 32x32 RGBA CPU data is uploaded to a real image, copied to
another image, and read back after a sentinel GPU fill of the staging
buffer. A different CPU payload is snapshotted by native
vkCmdUpdateBuffer, uploaded, and nearest-resized to 16x16 with actual
GPU pixel verification (each of the 256 expected values). The probe
also validates bad update alignment/pointers, real native RGBA texel
views, actual 17x9 linear-image layout, and typed descriptor writes
and copies. Descriptor resource retention after native update/copy,
failed multi-write atomicity, wrong kind/device, free/reset/destroy
and pool exhaustion all tested. SMP includes 32 independent native
layout/pool/set/update lifetimes on a shared device (4 threads x 8),
followed by four full independent GPU lifetimes, including abandoned
live descriptor pools/sets and references at owner teardown.

Representative actual log:

```text
PASS: native RGBA texel buffer view and parent lifetime
PASS: actual native linear image subresource layout (17x9)
PASS: 32 concurrent shared-device descriptor layout/pool/set/update lifetimes
PASS: real native descriptor buffer/image/sampler writes and copies, pool/set lifecycle (no shader consumption)
PASS: real GPU update/upload/copy/nearest blit and nonuniform readback
PASS: original SPIR-V main/main draw; 288 red, 736 blue pixels (geometry checked)
PASS: alternate SPIR-V vertexAlt/fragmentAlt draw; 128 green, 896 blue pixels (geometry checked)
PASS: abandon live native descriptor pool/set and referenced resources for owner teardown
PASS: 4 concurrent independent Vulkan GPU data-plane lifetimes
```

The original stock Android loader on both KosmicKrisp and MoltenVK
reports 32 missing dev procs, then vkCreateDevice -3, and successfully
cleans up instance and descriptor; fixture exits 7 (expected unresolved
blocker). The bridge generation still uses the exact same checked-in
registry and Python-only generator; no guest native compiler or added
guest C code in production.

| Regression | Result |
|---|---|
| Native/smp Release CLI build | Both pass, 0 errors; existing native artifacts reused |
| Native Core | 2452 pass / 1 skip / 0 fail |
| Generator | 8/8 pass |
| Compiler-free MSBuild GenerateGraphicsBridge | Pass (PATH restricted to python3 and sh) |
| Bionic actual GPU matrix | 8/8 pass: 2 drivers x token/HAL x native/SMP |
| Shared-device SMP descriptor lifecycle | 32 groups in each SMP run; actual live pool/set owner cleanup |
| Generated/legacy i386 GLES | Both real GLES 3.0 probes pass |
| Venus UAPI and absent direct driver fallback | Both pass |
| Stock Android loader | Both drivers 32 missing; device -3; cleanup pass, exit 7 |

Raw logs on the local test host: `/tmp/stage6b-matrix-*.log`,
`/tmp/stage6b-stock-*.log`, `/tmp/stage6b-native-core.log`,
`/tmp/stage6b-native-build.log`, `/tmp/stage6b-smp-build.log`,
`/tmp/stage6b-gles-*.log`, `/tmp/stage6b-venus*.log`.
