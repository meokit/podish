# Direct Vulkan: core device dispatch (stages 6a–6f)

> **Current backend policy:** Only the pinned, packaged KosmicKrisp host ICD is
> supported. Historical multi-driver results below describe earlier experiments,
> not supported configurations. Use `PODISH_KOSMICKRISP_LIBRARY`; see
> [host Vulkan build and selection](host-vulkan-apple.md).

> Historical milestone record. Previous transport/fallback comparisons are
> evidence from that stage, not current options. Current configuration and
> removal status: [host Vulkan and compositor](host-vulkan-apple.md) and
> [Android WSI](direct-vulkan-android-wsi.md).

**Latest update: stage 6f.** The actual stock Android 13 loader now
finds all mandatory core device procedures and creates the device
successfully on KosmicKrisp and MoltenVK. Its public entry points
run native queue/command-buffer allocation, GPU fill/copy, fence
wait and 4096-byte readback; with the trusted shader validator,
also a native triangle draw with verified pixels (see stage 6f).

Status remains experimental opt-in token/Android HAL personalities,
**not Vulkan 1.0 conformance, arbitrary legal Vulkan workloads, or WSI
support**. Guest features, resource and synchronization domains remain
explicitly restricted; calls outside these domains are rejected.
Venus, WebGPU ANGLE and production Android HAL selection are unchanged.

Historical stage 6a below added 24 operations and reduced the
stock loader's missing mandatory device procedures from 71 to 47.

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

# Stage 6c: shader resources, vertex/index draw and dynamic state (7 more operations)

The latest stock Android 13 loader logs contain **25 missing mandatory
device procedures** (71 at stage 5, 47 at 6a, 32 at 6b). Seven more
operations have genuine native semantics. This is still an experimental
opt-in bridge; standard loader logical device creation remains blocked.

## Reusable validated uniform profile

All shaders still pass the exact bounded guest snapshot through the
pinned official SPIRV-Tools Vulkan 1.0 validator and its grammar-aware
binary parser. No test hashes, exact code lengths or source-specific
signatures in production. The host's separate narrow compatibility
policy additionally accepts:

- At most one fragment uniform block in descriptor set 0, binding
  0..31, 1..4 flat vec4 float32 members, aligned explicit offsets
  within 256 bytes. No arrays, storage buffer, sampler/texture,
  descriptor arrays, writable resource or extension capabilities.
  Reflect required binding and minimum byte range from the actual
  declarations. The official validated instruction metadata checks
  that only a direct constant-member access chain and plain vec4
  load access this storage; no pointer escape, alias, nested dynamic
  indexing, or arbitrary native address.
- Resource interface checks are not a complete proof of arbitrary
  SPIR-V program semantics. The storage policy also bounds all
  aggregate pointer-chain indices and dynamic vector indices using
  the official parser's type and ID metadata. Only constant indices,
  or direct loads of the host's bounded vertex/instance builtins
  (0..2 and 0 respectively), can prove a dynamic index. Arbitrary
  shader-computed or uniform/attribute-derived array indices fail
  closed even when the module is legal Vulkan. Existing procedural
  triangle fixtures remain supported. This is not a custom binary
  decoder or a general-purpose SPIR-V dataflow verifier.
- Pipeline layout permits either zero or exactly one translated
  descriptor set layout and no push constants. At pipeline creation
  the reflected uniform binding must match a single uniform-buffer
  descriptor visible to the fragment stage. Store the reflected
  requirement with the native pipeline, independent of shader-module
  lifetime.
- Actual `vkCmdBindDescriptorSets`: graphics point, first set 0,
  one translated set, zero dynamic offsets, exact layout-token
  compatibility. Binding can occur before or inside a render pass.
  Draw requires initialized uniform slot, sufficient descriptor
  byte range and valid bound buffer interval. The resource interval
  is added to submit's GPU-read/staging bookkeeping; coherent mapped
  writes are uploaded each submit, explicit noncoherent flush still
  applies. GPU writes overlapping a graphics-read interval in the
  same command are rejected; transfer barrier destination stages
  now include appropriate uniform/index/vertex-attribute reads.
- Descriptor mutation/free/pool reset/destroy invalidates recording
  or executable commands that bound the affected set. Destroying a
  pipeline layout or set layout respects the conservative graphics
  object dependency graph. Owner teardown destroys native command
  pools, then descriptor pools, graphics objects, descriptor layouts,
  and subsequently referenced allocations. No outstanding GPU use
  survives an accepted synchronous submit.

Actual Bionic draw uses two different legally validated uniform
programs (binding 0 single vec4 and binding 3 two members), then changes
mapped buffer data and submits the *same* native recorded draw again.
All changed color pixels are verified, not just one sample; zero
descriptor layout, missing bind, too-short descriptor range, mutation
of bound descriptor after recording, malformed modules and unsupported
uniform arrays are rejected before native GPU execution. The bounded
metadata profile is reusable, not specific to the shader fixtures.

## Vertex and index binding, draw

The shader profile also accepts one plain vec2 float32 vertex input,
location 0, direct load only, no user varying outputs, no builtin
vertex/instance index in this vertex-attribute profile. Arbitrary
vertex input values are accepted, but arbitrary attribute-derived
memory indices are not. Native format features for R32G32_SFLOAT
are queried and the buffer feature bit exposed if supported.
One per-vertex binding 0, one attribute 0 of that format, aligned
stride 8..256 and nonoverlapping attribute interval inside stride.
Existing procedural vertex profile remains separate.

- `vkCmdBindVertexBuffers`, `vkCmdBindIndexBuffer` pass only actual
  device-owned bound buffer handles and validated offsets, usage
  and index type (uint16/uint32). Binding-only commands retain
  resource identities and are invalidated upon buffer destruction.
- Nonindexed draws still cover exactly three vertices, one instance,
  zero firstVertex/firstInstance. Vertex input draw requires a valid
  full three-attribute interval, even with a nonzero binding offset
  and padded stride. The interval participates in coherent staging
  and lifetime checks.
- `vkCmdDrawIndexed` supports one three-index triangle per command,
  one instance, zero signed vertexOffset and firstInstance,
  bounded firstIndex. The index buffer must have a live coherent
  guest staging mapping covering the exact selected index interval
  at submit time. After all other uploads, snapshot those 6/12
  guest bytes, check every value in [0,2], and upload **that exact
  validated snapshot** to the allocation's own existing native map.
  Does not trust guest addresses as host pointers or race a second
  read of mutable guest memory against index validation. Earlier
  validation only at record time would be insufficient: the probe
  deliberately changes the mapped index after EndCommandBuffer and
  the invalid submit is rejected before native execution. No GPU
  writer may overlap any graphics-read interval in the command.
  Noncoherent/unmapped or GPU-produced indices, arbitrary base
  vertex, restart, multi-instance and indirect commands are deferred.
  No claim that all spec-valid index buffers are accepted.

Bionic checks native nonindexed, uint16 indexed and uint32 indexed
draws, actual 288/128 triangle pixels, nonzero allocation/buffer/
firstIndex offsets and stride, combined uniform + indexed draw,
invalid index snapshot, and invalidation of recording with only a
bound resource. The original two procedural GPU programs still
produce exactly their original pixels.

## Registry-driven AAPCS64 FP and long-frame plumbing

The pinned registry supplies the C parameter declarations and types.
The generator now assigns integer and FP argument register banks
independently (x0..x7 and s0..s7/d0..d7), treating C array parameters
as decayed pointers and spilling subsequent scalar slots to the
caller's stack. FP values are copied as bits with FMOV, not converted.
The actual native `vkCmdSetLineWidth` call exercises a dispatchable
handle in x0 and float width in s0 through both guest personalities.
Structural checks cover the real registry signatures of SetDepthBias
(three FP registers), SetBlendConstants (pointer, not FP) and
WaitEvents (11 arguments, now representable).

Compact (64B) and extended (96B) frames retain identical bytes,
including fixed descriptor word 7. New long 112B frame (14 words,
args 7..12 after the descriptor, aligned 128B thunk stack) uses
0xc0705056/57. Exact frame size per operation and request matching
is generated for C#; token/HAL descriptor and owner validation
unchanged. Bionic actually tests rejection of a long request
masquerading as the compact QueueWaitIdle operation; the legal
compact call still works. **WaitEvents itself is not exported**:
the long ABI is tested structurally and the real ioctl size gate,
not yet via an accepted long-argument native operation. No artificial
production endpoint for testing the frame.

The ABI-only commit reproduced every previous token and HAL ELF byte
exactly (SHA256 token
`f50fcbebc07a43c64c00226dbe186146fcc40aac4d5dcb7f86d8acac964b9137`,
HAL `e5444ed1e0680e832229bc41ce33161f0c823e81efa73f8cd29c895be6a11530`).
Compiler-free generation remains intact; test-only glslangValidator
and Clang/LLD generate independent fixtures, never production libraries.

## Actual dynamic state

`vkCmdSetViewport`, `vkCmdSetScissor`, `vkCmdSetLineWidth`: native
commands, not guest emulation. Native pipeline dynamic-state structs
accept unique viewport/scissor/line-width enums, 1..3 states. Static
viewport/scissor pointers are not read when the corresponding state
is dynamic; their counts still equal one. Setters allow first 0,
count one, finite integer-valued positive viewport and bounded
nonnegative scissor, normal depth range 0..1. Draw checks required
states set and bounds inside active framebuffer; binding a static
pipeline conservatively invalidates corresponding dynamic state.
Core line width 1.0 really forwards the FP argument; wide lines
remain disabled, a width of 2 is rejected and poisons recording.
The test renders filled triangles, not line polygons, so pixel
observability comes from viewport/scissor, not a line-width visual
change. Native viewport offset (8,8), extent 16x16, and half-screen
scissor crop the original alternative triangle to exactly 16 green
pixels (1008 blue), both driver backends. Missing dynamic state
and invalid pointers are rejected.

Depth bias, blend constants, depth bounds and stencil state not yet
implemented: existing pipeline has no depth/stencil attachment,
no depth bias or blending. A genuine corresponding resource and
pipeline domain is needed before adding the rest, not resolver-only
setters. Indirect draw likewise still needs a validated GPU-visible
argument/index data strategy.

## Remaining stock loader mandatory device functions (25)

- Allocation/sparse (2): `vkGetDeviceMemoryCommitment`, `vkQueueBindSparse`.
- Other dynamic state (6): `vkCmdSetDepthBias`, `vkCmdSetBlendConstants`,
  `vkCmdSetDepthBounds`, `vkCmdSetStencilCompareMask`,
  `vkCmdSetStencilWriteMask`, `vkCmdSetStencilReference`.
- Indirect graphics (2): `vkCmdDrawIndirect`, `vkCmdDrawIndexedIndirect`.
- Compute (3): `vkCreateComputePipelines`, `vkCmdDispatch`, `vkCmdDispatchIndirect`.
- Attachment/resolve (3): `vkCmdClearDepthStencilImage`,
  `vkCmdClearAttachments`, `vkCmdResolveImage`.
- GPU synchronization/query (6): `vkCmdSetEvent`, `vkCmdResetEvent`,
  `vkCmdWaitEvents`, `vkCmdBeginQuery`, `vkCmdEndQuery`,
  `vkCmdCopyQueryPoolResults`.
- Push constants, subpasses, secondary buffer (3): `vkCmdPushConstants`,
  `vkCmdNextSubpass`, `vkCmdExecuteCommands`.

Actual loader instance, physical discovery and failed device cleanup
still pass. The 25 remaining entry points must be addressed in real
spec-aware implementation slices before claiming the stock logical
device dispatch gate. Shader sampled texture read, general descriptors,
broader vertex/index/indirect data and synchronization remain further
work even beyond resolver completion. WSI/native buffers/HWC/full
Vulkan conformance and asynchronous execution are separate.

## Stage 6c actual verification (Apple M5 Max, 2026-12-05)

Representative real Bionic GPU output (both MoltenVK and KosmicKrisp):

```text
PASS: real GPU update/upload/copy/nearest blit and nonuniform readback
PASS: original SPIR-V main/main draw; 288 red, 736 blue pixels (geometry checked)
PASS: alternate SPIR-V vertexAlt/fragmentAlt draw; 128 green, 896 blue pixels (geometry checked)
PASS: real uniform shader binding 0, mapped data, 288 green then red pixels
PASS: real uniform shader binding 3, two vec4 members, 128 red then green pixels
PASS: real vertex-buffer draw, nonzero binding offset and stride, 288 red pixels
PASS: real uint16 indexed draw, validated submit snapshot, 128 green pixels
PASS: real uint32 indexed draw and uniform descriptor, 288 pixels, checked index snapshot
PASS: real dynamic viewport/scissor, clipping to 16 green pixels, FP line width 1
PASS: real GPU timestamp reset/write/availability/stride and blocking-wait rejection
PASS: fenced GPU fill and semaphore-ordered readback (4096 bytes)
```

| Regression | Result |
|---|---|
| Native and AArch64 SMP Release CLI builds | Pass, 0 errors (existing native artifacts reused) |
| Native Core | 2452 pass, 1 existing skip, 0 fail |
| Generator | 9/9 pass, including mixed FP and long frame encodings |
| Compiler-free MSBuild generation | Pass; PATH restricted to python3 and sh |
| Actual Bionic GPU draw/transfer/sync matrix | 8/8 pass, both drivers × token/HAL × native/SMP |
| SMP lifecycle | Existing 32 shared-device sync and 32 descriptor lifetimes; 4 concurrent full GPU lifetimes including abandon of live graphics, descriptor, vertex/index and mapped resources |
| Missing trusted validator | Real Bionic fail-closed, image/transfer still usable |
| Native generated/legacy i386 GLES and Venus UAPI/fallback | Both GLES 3.0 probes and both Venus probes pass |
| Stock Android loader | Both drivers: 25 missing procedures, vkCreateDevice -3, fd cleanup pass; expected exit 7 |

Raw logs: `/tmp/stage6c-matrix-*.log`, `/tmp/stage6c-stock-*.log`,
`/tmp/stage6c-validator-missing.log`, `/tmp/stage6c-native-core.log`,
`/tmp/stage6c-native-build.log`, `/tmp/stage6c-smp-build.log`,
`/tmp/stage6c-gles-*.log`, `/tmp/stage6c-venus*.log`.

# Stage 6d: compute, native indirect commands and push constants (6 more operations)

Actual stock Android 13 loader diagnostics now have **19 missing mandatory
device procedures**, down from 25 at stage 6c, 32 at stage 6b, 47 at stage 6a,
and 71 at stage 5. Six genuine core commands are added, not resolver-only
stubs. The experimental opt-in / Venus default policy is unchanged.

## Native compute pipeline and storage-buffer profile

`vkCreateComputePipelines`, `vkCmdDispatch` and the existing pipeline/
descriptor bind and destroy paths now support a bounded real compute
pipeline. The selected native queue must support compute. Graphics and
compute pipelines are different typed host objects; their pipeline and
descriptor binding state is independently tracked, and native compute
objects share the existing lifetime/rollback gate and pipeline cache.

All SPIR-V remains validated by pinned official SPIRV-Tools with actual
Vulkan 1.0 environment checking first; the compatibility policy then
reflects metadata from its official binary parser. The initial compute
domain is deliberately **one invocation** (local size 1,1,1 and
dispatch group count 1,1,1); no general workgroup scheduling, parallel
storage writes, workgroup variables, atomics, loops, barriers,
extensions or unproved memory indexing. It accepts one Vulkan 1.0
BufferBlock storage descriptor at set 0, binding 0..31, up to four
flat 32-bit float or integer vec4 members at aligned explicit offsets
within 256 bytes. The reflected block range must fit the descriptor
and actual bound allocation. Only directly addressed constant member
chains with plain typed vector loads/stores are permitted. The
existing pointer/aggregate bounds checks continue to reject escape,
alias, unproved array or vector indices and unsupported capabilities.

Both representations of workgroup size are checked, including a
WorkgroupSize builtin that may supersede the LocalSize execution mode.
The test-only SPIR-V assembly fixture with LocalSize 1,1,1 but
WorkgroupSize 2,1,1 is **legal under the official Vulkan 1.0 validator**;
the bridge rejects it as outside the one-invocation profile. This
avoids relying on a compiler fixture or only one metadata field to
prove the storage write domain.

Native compute creation reflects the actual shader binding and checks
a single storage-buffer descriptor visible to the compute stage in
the selected typed pipeline layout. At dispatch, require matching
bound set/layout, initialized descriptor, enough bytes, and actual
storage-buffer usage and memory identity. Descriptor mutation
invalidates a recording as before. Compute pipelines, sets, layouts
and underlying resources remain independently owned and stale or
cross-device tokens do not resolve.

For every directly accessed block member, reflect read/write access
and record the bounded 16-byte native buffer interval, not guest
addresses. Coherent bytes (even potentially conditionally written
members) are uploaded before submit, and only actual potentially
written intervals refreshed on successful queue completion. Thus
conditional stores do not clobber unrelated or newer guest bytes.
Noncoherent memory still uses explicit flush/invalidate. Native
transfer and compute memory barriers include shader/transfer/host
access stages as appropriate to the selected family. One compute
dispatch per command; conflicting overlapping ranges with another
GPU writer or compute-write/other-read in the same recording are
rejected. Separate completed submits can upload, execute compute
and transfer readback using real native memory dependencies. No
fake host arithmetic or CPU compute fallback.

Bionic exercises two genuinely different legally validated modules:
float storage buffer computation with mapped input/output and a
uvec4 computation on a GPU storage allocation never CPU mapped.
The integer alternative uploads via native copy, executes compute,
then copies to a separate mapped result buffer. Both verify expected
values and untouched adjacent sentinels, twice with changing inputs.
Too-short descriptor ranges, wrong entry names, invalid output
pointers, unsupported invocation sizes, stale set updates and
conflicting within-command access are rejected.

## Native indirect draw and dispatch

`vkCmdDrawIndirect`, `vkCmdDrawIndexedIndirect`,
`vkCmdDispatchIndirect` now record genuine native indirect commands,
rather than converting to direct draw/dispatch or accepting unchecked
driver reads. The same proven direct execution domain applies:

- One draw, vertex count three, instance count one, firstVertex and
  firstInstance zero. Indexed indirect: index count three,
  firstIndex/vertexOffset/firstInstance zero, one instance and
  actual checked uint16/uint32 index payload.
- Dispatch indirect group count 1,1,1 and the same compute profile.
- Four-byte aligned indirect offset, typed bound INDIRECT_BUFFER
  resource, exact native argument struct range (16/20/12 bytes).
  A one-draw stride is ignored by Vulkan; accepted 0 or aligned
  at least command size and normalized to the native struct size.
  No multiple draws, arbitrary indirect geometry/counts or
  GPU-generated indirect argument support.
- At actual submit, arguments must be covered by a *live coherent*
  mapping of their exact owned allocation and existing emulator
  staging VMA. After normal uploads, take bounded local snapshot,
  check actual fields, upload the identical validated bytes to
  that object's controlled native mapping, then submit. Same
  approach for index data; reject overlapping index/indirect
  snapshots, or any same-command GPU writer to their ranges.
  Cannot rely on earlier record-time bytes or let concurrent
  guest modification race a second staging read against validation.
  No arbitrary host address accepted from guest code.
- Indirect binding's resource identity is retained in command
  transfer/graphics-read bookkeeping, so destruction and mapping
  changes cannot lead to unchecked native memory accesses.
  Noncoherent/unmapped indirect/indices and arbitrary GPU-generated
  argument flow are deferred, not silently accepted.

The Bionic fixture deliberately mutates indirect vertexCount,
firstInstance and groupCount **after** EndCommandBuffer and verifies
submit-time rejection; unmapping the argument buffer before submit
also rejects safely. Native nonindexed and indexed indirect draws
verify 288 red and 128 green pixels respectively; native indirect
compute verifies the same storage readback as direct dispatch.
The old validated direct/indexed/dynamic draws remain unchanged.

## Push constants

`vkCmdPushConstants` uses the existing uniform/compute profile,
not a new guest implementation. Shader validation accepts one
readonly Block in PushConstant storage for fragment or compute,
1..8 flat vec4 32-bit members with explicit aligned offsets in the
core 128-byte minimum limit. Only directly addressed constant
member/load accesses, no arbitrary pointer or unsupported resource
type. Actual shader metadata records required bytes; at pipeline
create verify the layout range and stage visibility.

Native pipeline layout supports at most one range starting at zero,
4-byte aligned size up to 128 and allowed core vertex/fragment/
compute stage flags (vertex *shader consumption* remains
unsupported). Native command requires exact layout token and
stage-mask match, valid queue/stage domain, aligned offset/size,
bounds and checked guest value bytes. It snapshots that bounded
payload in C# then calls native vkCmdPushConstants, which copies
values at recording time. Track initialized 4-byte words (including
partial writes) per current exact layout identity, reset when
binding a different push layout or resetting command recording;
draw/dispatch with an incomplete required interval is rejected.
No assumption of general layout compatibility across distinct
objects. Pipeline and layout ownership preserve lifetime even
when the module is destroyed.

A fragment-only push color produces 288 actual green pixels,
and the integer compute variant takes real factors and addends
from two partial push writes, producing different shader results
in repeated submissions. The test overwrites the guest payload
after recording and verifies the recorded original values were
used. Invalid range, wrong stage, bad guest pointer and incomplete
push coverage are rejected. The Vulkan generator remains Python-only
and derives the six added signatures from the same fixed registry.

## Actual remaining stock dispatch entries (19)

Partitioned from both actual Android 13 logs:

- Allocation/sparse (2): `vkGetDeviceMemoryCommitment`, `vkQueueBindSparse`.
- Remaining dynamic (6): `vkCmdSetDepthBias`, `vkCmdSetBlendConstants`,
  `vkCmdSetDepthBounds`, `vkCmdSetStencilCompareMask`,
  `vkCmdSetStencilWriteMask`, `vkCmdSetStencilReference`.
- Attachments/resolve (3): `vkCmdClearDepthStencilImage`,
  `vkCmdClearAttachments`, `vkCmdResolveImage`.
- GPU synchronization/query (6): `vkCmdSetEvent`, `vkCmdResetEvent`,
  `vkCmdWaitEvents`, `vkCmdBeginQuery`, `vkCmdEndQuery`,
  `vkCmdCopyQueryPoolResults`.
- Subpasses/secondary command buffers (2): `vkCmdNextSubpass`,
  `vkCmdExecuteCommands`.

These need actual spec-aware implementations (depth/stencil/MSAA
resource and dynamic-state semantics, GPU event lifetime/deadlock
safety, query and long-frame work, subpass/inheritance state).
Neither stock vkCreateDevice nor broad core functionality is
claimed. Stock instance and physical enumeration are still genuine
and its failed device dispatch cleanup still succeeds. The broader
compute/storage, descriptor image consumption, general parallel
workgroups, indirect GPU output chaining, WSI and async queues
are separate future gates even after all entries are implemented.

## Stage 6d actual verification (Apple M5 Max, 2026-12-05)

Representative native Bionic output on both drivers:

```text
PASS: real float storage compute, mapped input/output and untouched sentinel
PASS: real native indirect dispatch, validated GPU-visible argument snapshot and mapping lifetime
PASS: real uint storage compute, GPU-only allocation and native transfer readback
PASS: real compute push constants, partial writes and record-time snapshot
PASS: real native indirect dispatch, validated GPU-visible argument snapshot and mapping lifetime
PASS: real indirect GPU draw, checked args, 288 red pixels
PASS: real indexed indirect GPU draw, checked args and indices, 128 green pixels
PASS: real fragment push constants, 288 green pixels and captured recording bytes
PASS: real GPU timestamp reset/write/availability/stride and blocking-wait rejection
PASS: fenced GPU fill and semaphore-ordered readback (4096 bytes)
```

| Regression | Result |
|---|---|
| Native and AArch64 SMP Release CLI build | Both pass, 0 errors (existing native artifacts reused) |
| Native Core | 2452 pass, 1 existing skip, 0 fail |
| Generator | 9/9 pass |
| Compiler-free MSBuild generation | Pass with PATH restricted to python3 and sh |
| Bionic actual GPU matrix | 8/8 pass, both drivers × token/HAL × native/SMP |
| SMP lifecycle | Existing shared-device sync and descriptor suites, four full concurrent GPU lifetimes; live compute pipelines, argument/storage maps and graphics objects abandoned at owner teardown |
| Previous shader/transfer/descriptor/sync | All pass, including original exact pixels |
| Missing trusted validator | Fail closed; image/transfer still usable |
| Native generated/legacy GLES and Venus UAPI/fallback | Both GLES 3.0 probes and both Venus probes pass |
| Stock Android loader | Both drivers: 19 missing procedures, vkCreateDevice -3, fd cleanup pass; expected exit 7 |

Raw logs: `/tmp/stage6d-matrix-*.log`, `/tmp/stage6d-stock-*.log`,
`/tmp/stage6d-native-core.log`,
`/tmp/stage6d-native-build.log`, `/tmp/stage6d-smp-build.log`,
`/tmp/stage6d-validator-missing.log`, `/tmp/stage6d-gles-*.log`,
`/tmp/stage6d-venus*.log`.

# Stage 6e: GPU events, occlusion/query copies, subpasses and secondary commands (8 more operations)

Eight genuine native core operations added. Stage-5 stock Android 13
loader's 71 missing device procs have successively dropped to 47,
32, 25, 19 and now **11**. No resolver-only stubs, CPU rendering
fallbacks or changes to default Venus/ANGLE selection.

## GPU event recording and submission-time signal proof

`vkCmdSetEvent`, `vkCmdResetEvent`, `vkCmdWaitEvents` are genuine
native commands. Events remain per-device typed objects, protected
by the existing owner/descriptor/arena and synchronous pending gate.
Record immutable bounded actions (32 per command, up to eight
unique same-device events in a wait). Snapshot and validate the
event array and memory barrier; pass only translated native handles.

Scope: outside render passes, graphics/compute transfer-capable
queue, nonzero set/reset masks drawn from top/transfer/bottom,
wait destination TRANSFER, source exact OR of earlier signal
stages, or HOST for host-set events. Do not mix host and GPU
source groups in this slice. Zero or one validated core memory
barrier, transfer read/write access masks plus host read/write
only for the proper source stage. No buffer/image barriers,
extension/pNext or arbitrary nested native addresses.

Native event status is always queried from the driver. The host
tracks only unambiguous completed signal stage provenance. At
submit, for every recorded wait, resolve state from the last
earlier set/reset in that command, or actual native status and
provenance from a completed earlier submission/host signal.
Require all waited events actually set by this order and exact
source-stage match. A future GPU signal or later host thread
cannot satisfy a wait under the lifetime gate; such a command
is rejected **before vkQueueSubmit**, not sent to a deadlocking
native queue. Repeated set without reset is excluded to keep
provenance unambiguous. A host set after an already-set GPU
event follows the actual native host call, but marks provenance
unknown until reset and fresh signal. Signal stage state is
committed only after successful completed execution. Event
destruction invalidates all recorded users.

During independent bring-up, MoltenVK 1.4.1 did not publish the
expected final reset status for a same-event GPU set then reset
in one submission, whereas KosmicKrisp did. Real separate
set and reset submissions work on both. The common portable
profile therefore limits each event to **one state transition
per command** (several waits may follow a set), rejecting the
other case rather than faking its status. Multi-event set/wait,
GPU set followed by wait in the same command, completed
earlier GPU signal, and actual host-set wait all execute on
both real drivers. Native GPU fill/copy and actual host-signal
upload/copy verify all 4096 bytes. Negative waits before signal,
host reset after recording, stale handles, foreign event arrays,
bad barrier pointers and unsupported long-frame tail args are
tested. No guest code handles event state.

`vkCmdWaitEvents` is the first accepted production operation
using the 11-argument 112-byte long ioctl frame, in both token
and HAL personalities. The generator uses the same pinned
registry; actual Bionic calls with valid tail arguments execute
on the driver. Long-frame size and AAPCS64 stack-slot structure
are covered by the existing compiler-free generator test.

## Native occlusion queries and GPU query copies

`vkCmdBeginQuery`, `vkCmdEndQuery`, `vkCmdCopyQueryPoolResults`
join the existing timestamp/reset/status path. Query pools are
typed as timestamp or core imprecise occlusion (graphics
queue). Optional precise flag, pipeline statistics and extensions
remain disabled. One active occlusion query inside a matching
render pass subpass; no nesting, inherited queries or query
carried across subpass. Begin/End record genuine native
commands; end render pass/subpass rejects a still-active query.

The submission-time query state machine processes ordered reset,
timestamp, begin, end and copy actions for each bounded query
slot. State transitions Uninitialized -> Reset -> Active ->
Available (timestamp skips Active); reset before use required.
Copy does not alter state. A WAIT GPU copy must have a producing
query earlier in the recording or a completed earlier submit;
never wait for reset/uninitialized/future query slots.
A no-WAIT GPU copy supports prior completed available results,
not a potentially unfinished query in this command. Driver
query-pool status and CPU results still use native calls,
including native NOT_READY with availability for reset queries.

Observed cross-driver difference: MoltenVK overwrote the
unavailable value slot during a no-WAIT GPU query copy, whereas
KosmicKrisp left the value untouched as specified. The accepted
GPU copy profile restricts to known available slots on both
drivers rather than fabricating availability or result bytes.
This is a deliberate limited query domain, not a claim that
all valid no-WAIT query copies are implemented.

GPU copies use actual native dstBuffer, offset/stride/flags;
1..8 queries, result width 32/64, optional availability or
WAIT, no PARTIAL. Validate entire range and alignment, stride
up to 4096, normalize ignored zero stride for one query.
Record each output row's exact allocation interval, not guest
pointers. Existing coherent readback refreshes only those
rows, preserving padding and unrelated guest writes; explicit
noncoherent invalidation remains valid. Query pool destruction
invalidates all recorded references, including copies; buffers
follow the usual transfer lifetime rules. Commit query state
only after actual GPU queue completion.

Bionic records one real draw inside an imprecise occlusion
query and a second empty query returning zero. Actual native
host results are compared to GPU-copied 64- and 32-bit results
with availability and padding. WAIT on same-recording end,
no-WAIT prior completed result, unavailable copy rejection,
host NOT_READY, reset-before-begin, unsupported precise flag,
active-query render-end, and destruction invalidation all
tested. Timestamp query results likewise GPU-copy to mapped
buffer and match actual driver results/stride padding.

## Two-subpass native render pass

`vkCmdNextSubpass` and existing creation/bind/render state
now accept one or two subpasses using a single shared RGBA8
single-sample color attachment. The two-subpass path requires
the actual 0->1 framebuffer-region dependency with color
attachment output stages, source color write and destination
color read/write. All nested subpass descriptions and references
are validated and translated; no input/depth/resolve/preserve
attachments, arbitrary dependencies or multi-attachment layouts.
Native graphics pipeline must target a valid subpass index;
binding requires exact active pass and current index. Begin
starts at zero; next requires no active query and advances
the checked index, clears bound pipeline, end only allowed
in final subpass. Image ownership/layout remains a single
render-pass use and actual color content preserved between
the two native subpasses.

The real GPU first draws the original larger red triangle,
then a smaller green triangle after native NextSubpass; readback
is exactly 160 red + 128 green + 736 blue pixels. Invalid
dependency/index, wrong-subpass pipeline and early end rejected.

## Inherited secondary graphics execution

`vkCmdExecuteCommands` uses real allocated secondary
VkCommandBuffer objects through the same token/HAL wrappers.
Only level 1 allocated from the selected graphics family,
RENDER_PASS_CONTINUE usage, one exact typed inherited render
pass/framebuffer and valid subpass index. The guest LP64
56-byte VkCommandBufferInheritanceInfo is snapshotted and
reconstructed with native handles; no pNext, inherited
query/pipeline statistics, simultaneous use, nested secondary,
transfer/compute or arbitrary inheritance. Secondary record
commands limited to actual static procedural graphics pipeline
bind and direct triangle draw (no vertex/index, dynamic,
descriptor or push-constant resources in this secondary
profile). Other functions remain genuine in primary but are
rejected for secondary. Secondary direct submit rejected.

Primary render pass/next-subpass contents may be INLINE or
SECONDARY_COMMAND_BUFFERS. In secondary-mode subpass, reject
inline commands; one native vkCmdExecuteCommands with one
nested dispatchable wrapper from the exact device,
executable secondary with identical inherited framebuffer/
subpass. Resolve nested guest wrapper through authoritative
arena/token identity; no arbitrary native handles. No second
live primary reference to that secondary until first primary
actually reset/begun/freed, even if host rejection marked it
invalid. Keep historical graphics references (including
inherited objects) and clear primary current binding/dynamic/
descriptor state, which is undefined after secondary execution.
Submit rechecks secondary membership, executable state and
all merged typed object dependencies. Secondary reset,
implicit re-begin, free, pool reset/destroy invalidate primary
references; owner teardown closes command pools before native
graphics descendants.

Bionic runs the same real two-subpass sequence with subpass 0
inline, subpass 1 recording a native secondary; same exact
160/128/736 pixel counts. Wrong subpass or inherited object,
non-command nested wrapper and secondary direct submission
rejected. SMP workers vary explicit secondary reset/free,
pool reset/implicit re-begin and abandon live secondary
references at owner teardown. Full secondary transfer,
resource/dynamic state, query inheritance, multiple executions
and simultaneous use remain outside this slice.

## Remaining stock loader mandatory entries (11)

- Allocation/sparse (2): `vkGetDeviceMemoryCommitment`,
  `vkQueueBindSparse`.
- Remaining dynamic (6): `vkCmdSetDepthBias`,
  `vkCmdSetBlendConstants`, `vkCmdSetDepthBounds`,
  `vkCmdSetStencilCompareMask`, `vkCmdSetStencilWriteMask`,
  `vkCmdSetStencilReference`.
- Attachments/resolve (3): `vkCmdClearDepthStencilImage`,
  `vkCmdClearAttachments`, `vkCmdResolveImage`.

Continue with real depth/stencil, blend and multisample
resource/pipeline domains and legal lazy/sparse policy, not
feature-disabled success stubs. Standard stock device-dispatch
creation still fails and cleans up; neither full Vulkan nor
Android WSI/HAL production compatibility is claimed.

## Stage 6e verification (2026-12-05)

Apple M5 Max, actual Bionic Android 13 guest, KosmicKrisp and
MoltenVK 1.4.1, official pinned SPIRV-Tools host validator. All
eight independent combinations of driver x token/HAL x native/
4-vCPU SMP passed the full draw + sync probe. Each SMP run
executes four concurrent owner lifetimes and the abandoned
owner fixture. Examples of actual outputs:

- GPU set/reset/wait events, long ioctl frame, host/earlier
  signals and 4096-byte readback.
- Real imprecise occlusion query, drawn/empty results,
  GPU-query-copy and availability/padding; actual timestamp
  GPU-copy and strided readback.
- Two native color subpasses, then separate inherited secondary
  execution: each 160 red, 128 green, 736 blue pixels.
- Existing GPU transfer, graphics, descriptors, compute, push
  constants, indexed/indirect draw/dispatch, native fence and
  semaphore paths pass on both drivers.
- Native and SMP CLI Release builds successful; Native Core
  2452 passed, 1 skipped, zero failures.
- Generator 9/9, GenerateGraphicsBridge with PATH containing
  only Python 3 and shell (no cross compiler).
- Missing host validator fails closed, with image/transfer
  paths still available. Generated and legacy i386 ANGLE GLES
  3.0 probes pass; existing Venus path and unavailable-direct
  driver fallback pass the device/UAPI probe.

The actual unmodified Android loader fixture was rerun with
both drivers: instance and physical device discovery succeeds;
exactly the eleven device procedures listed above are missing,
vkCreateDevice returns -3, and error cleanup releases the
instance and descriptor (fixture exit 7, expected). No
production loader selection was changed.

Reproduce the full GPU matrix with
`PODISH_VK_SYNC=1 PODISH_VK_DRAW=1` and combinations of
`PODISH_VK_HAL_WRAPPERS=0/1`, `PODISH_VK_SMP=0/1`
using `tests/vulkan/run-direct-bridge.sh`, the matching
native/SMP CLI, Android rootfs and host driver. Draw mode
also runs the existing compute regression. For the loader
use `tests/vulkan/run-android-vulkan-loader.sh`. Local
acceptance logs: `/tmp/stage6e-matrix-*.log`,
`/tmp/stage6e-stock-*.log`, `/tmp/stage6e-native-core.log`,
`/tmp/stage6e-{native,smp}-build.log`,
`/tmp/stage6e-{generator,python-only,validator-missing}.log`,
`/tmp/stage6e-gles-*.log` and `/tmp/stage6e-venus*.log`.


# Stage 6f: final core dispatcher entries and stock loader GPU path

The 71 stage-5 missing mandatory device procedures have successively
dropped to 47, 32, 25, 19, 11, and now **zero**. The pinned registry's
137 Vulkan 1.0 names plus EnumerateInstanceVersion are present in the
generated ELF (136 forwarding entries and two generated resolvers).
This is entry-point completeness, **not** implementation of every legal
Vulkan argument or feature combination.

## Blend and bounded render attachment clear

RGBA8 optimal format properties expose the actual native
COLOR_ATTACHMENT_BLEND bit. Graphics pipelines support one attachment
with finite normalized blend constants, core ordinary source/destination
factors 0..13 (no dual-source), core blend operations 0..4, color write masks
0..15, no logic op or extensions. Disabled blend fields are canonicalized.
Dynamic blend constants snapshot sixteen guest bytes and forward the
real native setter; draws require all accepted dynamic states previously
recorded. One color attachment clear with one checked rectangle wholly
inside the render area and exactly one layer records actual
vkCmdClearAttachments. Test: 288 magenta triangle pixels from a red
shader blended onto blue, 720 unchanged blue, and sixteen green pixels
in the explicit attachment-clear rectangle. Invalid pointer/rectangle
poisons recording.

## Native 4x MSAA draw and image resolve

Actual native image format queries expose sample counts 1 and 4 only
where supported for optimal RGBA8 color attachments without sampled or
transient usage. Image, render pass and pipeline sample counts must
match; framebuffer validates native typed view parent, format and count.
No sample shading, alpha-to-coverage, sample masks, multisample texture
consumption, or implicit resolve attachments. Existing buffer-image
copy/blit routes require single-sample color images. vkCmdResolveImage
accepts one full same-size RGBA8 region from bound 4x image in transfer
source layout into distinct bound 1x optimal transfer-destination image;
validates format capability, aspect, extent, layout, defined source,
and ownership. Uses the actual native resolve and transfer ordering.

The Bionic probe creates a 4x image and native multisample graphics
pipeline, draws the triangle, resolves into the single-sample image and
copies to mapped readback. Both drivers produce opaque red/blue interior
and actual mixed edge pixels, with geometry and alpha checked. It does
not assume exact cross-driver sample positions.

## Native depth/stencil domain and dynamic state

One actual D32_SFLOAT_S8_UINT optimal single-sample 2D image, whole depth
and stencil aspects, with native format query and exclusive unmapped
allocation. Only DEPTH_STENCIL_ATTACHMENT usage plus optional
TRANSFER_DST. View format matches image, no color/texture/raw buffer
copies. Both aspects must be initialized using actual whole-image
vkCmdClearDepthStencilImage in transfer-destination layout (finite depth
0..1, 8-bit stencil); transition to DEPTH_STENCIL_ATTACHMENT_OPTIMAL
with explicit early/late fragment-test access. Repeated render LOAD
requires a recorded same-layout depth/stencil dependency or a real
transfer-to-depth transition. Depth and stencil contents remain defined
only through the checked LOAD/STORE render domain.

One RGBA8 single-sample color attachment plus one depth/stencil
attachment in a single inline subpass. Framebuffer retains both exact
view ancestors; depth resource, layout, initialization and lifetime
are verified at record and submit. Depth/stencil multispass/secondary,
sampled depth and arbitrary attachment layouts remain unsupported.
Depth clear inside a pass reuses bounded vkCmdClearAttachments for
depth, stencil or both; validates aspect and value and canonicalizes
ignored union fields.

Pipeline state supports actual core compare operations, depth test/write
and stencil test, equal front/back core stencil ops and 8-bit masks and
reference. Static or dynamic finite depth bias with clamp fixed at zero
(depthBiasClamp not enabled). Dynamic compare/write/reference setters
accept FRONT_AND_BACK and 8-bit values, setting required recorded state.
vkCmdSetDepthBounds itself is legal core recording with finite ordered
0..1 bounds even with optional depthBounds disabled; genuinely call
the native setter. The feature and dynamic/active bounds-test pipeline
remain rejected. No feature is enabled simply to satisfy the loader.

The independent depth vertex shader uses z=0.5 and the same officially
validated shader profile as other modules. Six actual render passes
show 0/0/288/0/288/0 red pixels (remaining blue): equal depth fails,
wrong stencil fails, negative dynamic bias + masked stencil passes
and writes depth and stencil, repeat fails due to written depth,
depth attachment clear restores draw while preserving written
stencil, stencil attachment clear changes comparison result.
Both drivers pass. Invalid clamp/bounds, active depth bounds feature,
wrong DS view/framebuffer and live framebuffer parent lifetime tested.

## Actual memory commitment and disabled sparse domain

Native capability observations on Apple M5 Max:
KosmicKrisp memory flags 0x0f only; MoltenVK memory flags 0x01,
0x0f and 0x11 (DEVICE_LOCAL|LAZILY_ALLOCATED). Both report
sparseBinding false and no sparse queue flags. KosmicKrisp depthBounds
false, MoltenVK true, but this bridge enables neither.

Permit exact native 0x11 lazy memory type, never mapped. Keep
native indices, filter requirements for all buffers and all
non-transient images to ordinary memory types. A native optimal
single-sample RGBA8 COLOR_ATTACHMENT|TRANSIENT_ATTACHMENT image
can bind a native supported lazy allocation with the same exclusive
bound-allocation lifecycle; no transfer/sampled usage. Framebuffer
requires color STORE_OP_DONT_CARE and no depth attachment for transient
color. EndRender marks discarded content undefined. Real
vkGetDeviceMemoryCommitment calls the driver only for typed same-device
lazy allocation, writes actual value if bounded by allocation size,
and leaves output untouched on wrong kind, stale or foreign handle.
There is no defined Vulkan commitment query for non-lazy allocations
(VUID-vkGetDeviceMemoryCommitment-memory-00690). Void guest ABI
discards internal rejection; never invent a commitment value.

MoltenVK on this host actually creates the lazy allocation and
transient image, executes native render clear and occlusion query
with discarded color, verifies completion and queries commitment
before/after. KosmicKrisp has no lazy type and tests non-lazy query
rejection, not fabricated zero. Both test no sparseBinding support:
physical queue query masks SPARSE_BINDING bit, sparse resource flags
and feature enabling remain rejected. QueueBindSparse resolves only
an authoritative actual queue, returns FEATURE_NOT_PRESENT for this
disabled domain without reading nested guest bind arrays or invoking
the driver. There is no accepted queue with SPARSE_BINDING
(VUID-vkQueueBindSparse-queuetype), and no successful sparse stub.

## Actual stock Android 13 libvulkan success

Public entry points from the stock libvulkan.so loaded through the
real Bionic linker and test-only Bionic property-selected HAL
fixture. No guest loader rewrite or bypass. Device creation succeeds;
loader overwrites the ICD magic on device, queue and command buffers
with its real dispatch words, authoritative C# arena identity remains
the routing basis.

The stock probe uses legal core Vulkan calls only: device queue,
two buffers/allocations/bind, command pool and primary command
allocation, fill/copy, explicit transfer-to-transfer and transfer-to-host
memory dependencies, native fence submit/wait, mapped readback of
all 4096 bytes, actual destruction and descriptor close. Explicit
single core VkMemoryBarrier on transfer->transfer or transfer->host
was added to CmdPipelineBarrier, with snapshotted stype/pNext,
validated access/stage and no arbitrary nested resource references.
With PODISH_VK_STOCK_DRAW=1 and trusted validator, the same program
also runs the original native vertex/fragment triangle through public
stock functions, then image-to-buffer readback of exactly 288 red
and 736 blue pixels. Both drivers passed.

The fixture remains opt-in: no Android native buffer, swapchain,
surface, presentation, Android gralloc/HWC, or full application
feature compatibility claimed. The host still supports a bounded,
synchronous, limited Vulkan 1.0 profile, not full optional features,
descriptors/shaders, resource formats, synchronization, or arbitrary
render pass semantics.

## Stage 6f verification (2026-12-05)

Apple M5 Max, actual Android 13 Bionic guest, KosmicKrisp and
MoltenVK 1.4.1, pinned trusted SPIRV-Tools validator.

| Test | Result |
| --- | --- |
| Native/SMP x token/HAL x both drivers | All 8 combinations PASS, full draw+compute+sync+transfer matrix |
| SMP owner lifecycle | Four concurrent independent lifetimes; abandoned depth/stencil framebuffer/view/pipeline and (MoltenVK) lazy transient image/query/allocation released at owner close |
| New fixed-function draw | Both drivers: blend 288 magenta/720 blue/16 green, depth/stencil 0/0/288/0/288/0 red, 4x MSAA resolved real edge pixels |
| Lazy memory | MoltenVK actual transient render/commitment, KosmicKrisp absent lazy type; disabled sparse and invalid commitment rejected |
| Stock unmodified Android 13 loader | Both drivers, Native and 4-vCPU SMP: device success, zero missing procedures, real fenced 4096-byte fill/copy readback, native 288-red/736-blue triangle pixels and descriptor cleanup |
| Native and AArch64 SMP CLI Release build | PASS (existing native baseline artifacts reused) |
| Native CLI Release publish | PASS |
| Native Core | 2452 passed, 1 skipped, 0 failed |
| Python-only generation | 9/9 tests; GenerateGraphicsBridge with only Python/shell in PATH |
| Missing trusted validator | Fails closed, image/transfer still PASS |
| Existing Generated and Legacy i386 GLES 3.0 | Both PASS |
| Venus and unavailable-direct-driver fallback | Both device/UAPI probes PASS |

Reproduction: for the direct matrix, run
`tests/vulkan/run-direct-bridge.sh` with
`PODISH_VK_SYNC=1 PODISH_VK_DRAW=1` and all combinations of
`PODISH_VK_HAL_WRAPPERS=0/1`, `PODISH_VK_SMP=0/1`, using
the matching native/SMP CLI. For the stock loader, use
`tests/vulkan/run-android-vulkan-loader.sh` with
`PODISH_VK_STOCK_DRAW=1`, the trusted validator path, and
`PODISH_VK_SMP=1` for the SMP CLI. Without draw the stock fixture
requires no shader validator.

Local logs: `/tmp/stage6f-matrix-*.log`,
`/tmp/stage6f-stock-draw-*.log`, `/tmp/stage6f-stock-smp-*.log`,
`/tmp/stage6f-host-caps.log`, `/tmp/stage6f-native-core.log`,
`/tmp/stage6f-{native,smp}-build.log`,
`/tmp/stage6f-native-publish.log`,
`/tmp/stage6f-{generator,python-only,validator-missing}.log`,
`/tmp/stage6f-gles-*.log`, `/tmp/stage6f-venus*.log`.
