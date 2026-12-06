# Direct Vulkan 1.4 roadmap — first promoted extension slice

> Historical restricted implementation: superseded by [Vulkan lightweight passthrough](vulkan-lightweight-passthrough.md).

Baseline: Android branch `8be2f310`. Only the explicitly selected trusted
KosmicKrisp ICD is supported (`PODISH_KOSMICKRISP_LIBRARY`, actual driver
ID 28). Guest HAL and token personalities remain a **restricted, experimental
Vulkan 1.0 profile**, not a conformant 1.0/1.1/1.2/1.3/1.4 implementation.
No native driver version is copied as the guest version.

## Fixed registry and measured host

The checked-in `graphics/bridge/vulkan_registry.json` is now a reproducible
inventory of the fixed Vulkan-Headers revision
`6802bb4733b63ed5efd3adb308a6c885ef180ea1`, XML SHA256
`55ec60950cfb18c3575dcf5fd52741b2bb70eb1e466408f803a91049973ee6fb`.
Counts below are **new commands introduced by each core version**, not
cumulative; SC entries excluded. The inventory includes canonical command
signatures, 97 command aliases, 92 KHR/EXT promoted extension entries (including
transitive EXT→KHR→core promotions), and 570 structure/alias records (member declarations, sType values, pNext
domains). It also retains registry core and extension feature requirements
with conditions/dependencies and the exact promotion path. Unconditional
core-required features and conditionally required/optional feature groups
must be audited independently of command presence; the registry groups
are a starting inventory, not a complete conformance proof. It is not a
list of automatically forwarded commands.

| Core version | Registry commands | Guest core scope now |
|---|---:|---|
| 1.0 | 137 | Existing restricted core dispatch; real draw/compute/transfer and loader device creation, incomplete legal workload support |
| 1.1 | 28 | No new core names; seven properties2, three requirements2 and two bind2 KHR names supported within profile |
| 1.2 | 13 | No new core names; driver properties KHR query |
| 1.3 | 37 | No new core names; synchronization2/dynamic rendering/etc. not yet exposed |
| 1.4 | 19 | No new core names; two map_memory2 KHR names supported within profile |

Actual native measurement:
[complete native query log](../tests/vulkan/capabilities/kosmickrisp-m5-max-mesa-26.2.7.txt).
Apple M5 Max, Mesa 26.2.7 KosmicKrisp, driver ID 28;
**instance 1.3.354, physical device 1.4.354**. The native driver reports
14 instance extensions and 136 device extensions. Family 0 has graphics,
compute and transfer, one queue, 64 timestamp bits, transfer granularity
(1,1,1). Memory type 0 flags 0xf, heap 0 size 64 GiB. These are measured on
one machine, not specifications for all native deployments.

The host-only diagnostic uses the pinned official C headers to independently
query actual aggregate Vulkan 1.1/1.2/1.3/1.4 feature/property chains and
individual advertised promoted extension nodes. Aggregate chains are
conditioned on the actual physical API. Host instance API is used when
creating the native diagnostic instance, not an assumed 1.4 instance.
The generated guest libraries do not invoke this test or any compiler.

| Capability / property | Actual native observation | Guest policy |
|---|---|---|
| Timeline semaphore | 1 | No exposure yet, binary only |
| Buffer device address | 1 (capture replay/multi-device 0) | No exposure; needs opaque guest address/resource-domain design |
| Synchronization2, dynamic rendering, maintenance4 | 1 | No exposure yet |
| Dynamic rendering local read, maintenance5, maintenance6 | 1 | No exposure yet |
| Host image copy, push descriptor, global priority query | 1 | No exposure yet |
| Protected memory/pipeline protected access, rectangular/smooth/stippled lines | 0 | No exposure |
| Max 2D image dimension / max viewports | 32768 / 16 | At most 1024 / 1 |
| Max memory allocations / bound descriptor sets / push bytes | 4096 / 32 / 256 | At most 64 / 1 / 128 |
| Max compute workgroup invocations | 1024 | Existing reviewed compute/shader profile, not raw capability |
| VK_KHR_map_memory2 | Advertised | Guest lower to verified 1.0 staging, no native placed mapping |
| Android native buffers | Emulator-owned PGR1 backing | Existing independent allocator/mandatory write epochs and consumer retirement unchanged |

The full log records all observed extension names and feature/property values,
including features enabled on the host that the guest currently cannot use.
Host device 1.4 plus instance 1.3 does not justify 1.4 guest advertising.
Nor does presence of all core entrypoints prove mandatory semantics.

## First implementation

Guest policy is explicit, not the registry's native feature bits. The host
checks actual instance/physical API and actual KosmicKrisp identity. Each
approved extension has its scope, version, opcode and allowed guest profile;
both instance/device extension enumeration and creation use the same policy.
The capability decision is centralized in `DirectVulkanDevice.Promoted.cs`.
Core version remains 1.0 and new core spellings are not exported/resolved.
The generated KHR spellings share canonical operation enum names to avoid a
second host implementation when a later core profile is ready.

| Guest extension | Supported operation and domain | Host requirement |
|---|---|---|
| VK_KHR_get_physical_device_properties2 v2 | seven KHR physical query functions; base feature mask all zero; same guest-restricted base properties/format/queues as 1.0; non-sparse empty query | Existing native validated discovery and format calls |
| VK_KHR_get_memory_requirements2 v1 | binary buffer/image requirements from real native objects; empty sparse image count for non-sparse images; no dedicated/other chain yet | Real existing 1.0 requirements |
| VK_KHR_bind_memory2 v1 | actual native batch BindBufferMemory2/BindImageMemory2; validate all tokens, allocation type, alignment, range and overlap before native call; exclusive image allocations | Native core 1.1+ entrypoints |
| VK_KHR_map_memory2 v1 (promoted 1.4) | real existing allocation mapping/unmapping, coherent staging/flush/invalidate behavior; flags zero, no placed mapping | Existing 1.0 memory domain |
| VK_KHR_driver_properties v1 | single reviewed property chain node, actual driverID 28, guest-specific name/info, no native conformance version passthrough | Native core 1.2+, enabled properties2 |
| VK_ANDROID_native_buffer v7 | Existing gated direct private Android HAL extension; not a new promoted extension | Existing independent shared backing and driver import capability |

When native bind2 fails after potentially binding some elements, mark device
lost/quarantine all further operations except ordered wait/destroy. Native
partial success must never lead to host freeing referenced allocation early.
Both old and new bind operations share the same validation policy.
For requirements2/map2 the native equivalent 1.0 operation is sufficient
within the supported profile; the native extension need not be present.
No unknown native extension is exposed just because the ICD advertises it.

The guest ELF locally matches a known KHR name. Resolution sends only its
generated opcode, routing handle and resolver scope through the normal ioctl.
The host resolves exact HAL arena instance/device identity or token session
and tests availability (GIPA) or enabled device extension (GDPA).
Every promoted operation rechecks enablement at dispatch, even if an app
obtained an ELF symbol by another route. No host code pointer is exported.

The initial pNext policy uses generated sType/LP64 size metadata; input
structures copied into bounded storage, output headers read separately,
exact types and alignment checked. Only a single known
PhysicalDeviceDriverProperties output node or a zero-feature Features2
device creation root is supported; all other or nested chains fail closed.
The actual host pointer chain is constructed from trusted host local
structures. Guest addresses are never forwarded. No arbitrary guest
feature bits enter native creation. This is intentionally narrower than
general Vulkan valid usage. Unrecognized void-query calls leave output
untouched rather than pretending to return a successful fully-supported
property chain. Non-void calls return explicit failure.

Known base resource limits (images, allocation count, descriptor sets,
viewports, framebuffer and push constant limits) are clamped for both old
and new query APIs. Other native limits/memory topology remain legacy
native capability data, not a guarantee of guest support; broader property
virtualization and the mandatory minimum limit matrix are prerequisite to
any conformance/version increase.

## Next batches and version gates

1. **Copy commands2, renderpass2, requirements/maintenance**: translate
   versioned structs to the existing validated transfer/resource semantic
   domain, cover all extension-required call variants and explicit limits;
   avoid promising unsupported layout/resolve, multiview, dedicated
   allocation or device-group semantics. Add real copy/render GPU probes.
2. **Synchronization2 + timeline semaphore**: native feature availability
   must be queried and explicitly enabled only when requested. Support
   64-bit stage/access masks and actual timeline counter/host/queue
   semantics. Future waits must not hold Vulkan owner gate or depend on a
   guest thread prevented from running; use scheduler completion and
   resource retirement, not fake ready counters. Exercise cross-thread
   signal/wait and destruction, real GPU readback.
3. **Dynamic rendering, descriptor API, graphics pipeline state**:
   validate typed attachments, layouts, samples, access and render scope;
   actual draw with dynamic rendering and existing immutable/pipeline
   resource profiles, no empty render pass shim. Extend SPIR-V validator
   profile/feature enablement independently. Then promote supported dynamic
   state, maintenance, descriptor updates and command aliases as complete
   extension groups, with tests for version-specific semantics.
4. **Remaining 1.1–1.4 core and features**: separate mandatory core from
   optional feature bits and individual promoted extension requirements
   using fixed registry and specification. Provide a reviewed per-structure
   input/output chain policy, no arbitrary native pNext forwarding.
   Required base limits/features, formats, resource creation, queue and
   synchronization domains, shader environment, memory/address ABI, all
   mandatory dispatch and CTS coverage remain actual work. A lower native
   version may support individual extensions or true lowered equivalents;
   never enable bits or claim mandatory version semantics on that basis
   alone. Do not use another host driver as fallback.

## Reproduction and acceptance

Use actual Android 13 rootfs and pinned headers, trusted KosmicKrisp and
optional SPIRV-Tools validator path as documented in
[host Vulkan selection](host-vulkan-apple.md). Probe compilation is independent
of the Python-only guest ELF generation. Example:

```sh
python3 tests/vulkan/probe-host-capabilities.py "$driver" "$headers"
python3 tests/vulkan/verify-promoted-abi.py "$headers"
(cd graphics/bridge && python3 -m unittest test_generate.py)
PODISH_VK_PROMOTED=1 tests/vulkan/run-direct-bridge.sh "$cli" "$android" "$driver" "$headers"
PODISH_VK_PROMOTED=1 PODISH_VK_HAL_WRAPPERS=1 PODISH_VK_SMP=1 \
  tests/vulkan/run-direct-bridge.sh "$smp_cli" "$android" "$driver" "$headers"
PODISH_VK_STOCK_PROMOTED=1 tests/vulkan/run-android-vulkan-loader.sh "$cli" "$android" "$driver" "$headers"
```

Measured first-slice results (2026-12-05):
- Fixed-registry generator 10/10; 17 reviewed LP64 structure sizes/sTypes,
  member offsets and clamped property offsets verified against official
  C headers; MSBuild GenerateGraphicsBridge with PATH only Python + sh
  succeeds (AArch64 Vulkan/HAL/GLES and i386 GLES).
- Native CLI Release and AArch64 SMP builds pass; Native Core 2456 pass /
  one pre-existing skip; Wayland 49 pass. Browser Wasm AArch64 publish passes; actual native ANGLE generated GLES 3.0 probe passes.
- Actual stock Android 13 libvulkan creates both instance and device with
  extension enablement, all new query APIs, native bind2 buffer batch and
  image bind2, actual optimal clear/image→buffer GPU copy, fence wait and
  4096-byte map_memory2 readback: 1024 exact red pixels. Native and SMP.
- Direct token/HAL: four concurrent promoted independent instance/device
  lifetimes each, same real GPU result (4 x 1024 pixels per personality);
  rejected invalid feature enable, cyclic Features2 chain, duplicate
  batch binding before valid bind succeeds; core names remain absent.
- Old direct discovery with no extension enabled: promoted GIPA/GDPA
  absent; legacy mapped memory and buffer creation pass.
- Old direct token and SMP HAL GPU draw, uniform/index/indirect, compute,
  transfer, event/query/fence/semaphore and lifetime regression pass.
- Stock loader independent real gralloc native buffer with three actual
  Wayland compositor frames, epoch retirement/reacquire (including late
  consumer and cancelled acquire), native image→backing GPU release-copy,
  real triangle 288 red/736 blue and fenced readback pass. No CPU pixel
  relay or retired transport. Independent backing/fences native probe passes
  including pending acquire signal/cancel and 1024 red→green pixels.

This is an extension milestone, not Vulkan 1.4 conformance, Android full
desktop/game compatibility, or Linux ICD support.

## Second promoted slice — complete command groups, not version inflation

Baseline `d515bb97`. Two additional KHR groups are exposed within the same
restricted resource domain, **only when the guest instance enables
VK_KHR_get_physical_device_properties2**. The dependency is from the fixed
registry: a newer *native* core version does not replace the guest dependency.

| Guest extension | New operations | Actual implementation |
|---|---|---|
| VK_KHR_copy_commands2 v1 | CopyBuffer2, CopyImage2, CopyBufferToImage2, CopyImageToBuffer2, BlitImage2, ResolveImage2 | Real validated native 1.0 operations, each from an exact typed root/region snapshot |
| VK_KHR_maintenance3 v1 | GetDescriptorSetLayoutSupport; PhysicalDeviceMaintenance3Properties | Actual native core 1.1 query and guest-domain intersection; descriptor layout creation shares the same parser |

Copy2 supports the same single-region buffer transfers and whole-image
RGBA8 transfer domain as the old API, including nearest blit and four-sample
resolve. All six commands use the existing resource-range checks, image
layout and acquisition-epoch validation, native command recording, transfer
ordering, submit tracking and staging readback. Neither root nor region may
contain an unimplemented pNext. Invalid commands poison the recording and
cannot successfully end/submit. The extension resolver does not return native
pointers. Device enablement is checked again on command dispatch.

Maintenance3 uses the actual native support query for guest-accepted layouts.
Unsupported guest binding types/counts/flags/immutable samplers are outside
the profile and report false without forwarding them. A successful query
does not promise allocation success or unlimited quota. It does not create
a temporary native layout. Physical maintenance3 properties are queried
from the actual host and clamped to 16 descriptors per set and 32 MiB per
allocation. The physical properties2 chain accepts the reviewed driver
properties and maintenance3 nodes in either order, once each, with a
bounded two-node chain and exact output headers.

`DirectVulkanCapabilityPolicy` is independent of runtime host library loading.
Eight unit cases verify version combinations 1.0/1.1/1.3/1.4 and optional
guest instance extension state. This does not add support for another ICD:
production still requires the KosmicKrisp identity probe's native 1.2
minimum. Copy2/requirements2/map2 are lowered semantics independent of native
promotion version; bind2/maintenance3 require native core 1.1, driver
properties native core 1.2. No new guest core names or advertised core
version. Both native instance and physical API limit the policy.

### Why RenderPass2 and other maintenance groups are not yet advertised

The registry explicitly requires
`(VK_KHR_multiview + VK_KHR_maintenance2) OR guest Vulkan 1.1` for
`VK_KHR_create_renderpass2`. Multiview has a mandatory extension feature and
requires actual per-view image-layer/render/shader semantics, not a
feature bit that may be set true for an implementation supporting only
viewMask=0. The host has multiview (max views 32), but this guest does not:
single-layer image lifetime, pipeline and shader profile must first grow.
Advertising RenderPass2 alone at guest 1.0 would be inconsistent, even with
all four zero-view KHR commands implemented. No unreachable stub or
dependency advertisement was added.

For the next implementation, split CreateRenderPass into a bounded guest
decoder and a normalized render-pass input consumed by the existing
validation/native recording and lifetime helpers. Version 2 decoder must
validate all attachment descriptions/references, view masks, dependencies,
aspect masks, correlation masks and begin/end subpass structures before
passing normalized data to the semantic helper. Keep the four KHR names
unadvertised until dependencies are truly met. Acceptance needs actual
multilayer rendering/readback, not just an identical single-view triangle.

Maintenance4 requires guest core 1.1 and mandatory `maintenance4` feature
semantics (not simply three resource requirements queries), including
limits and creation compatibility. Defer until the guest API is ready;
do not report it because the actual host has it. A useful independent
earlier slice is KHR dedicated allocation on top of requirements2:
query native VkMemoryDedicatedRequirements for exact resource, support
VkMemoryDedicatedAllocateInfo through authoritative typed resource
identity, enforce allocation size/type and exclusive resource binding,
and handle allocation-before-bind, destruction and device rollback.
Do not expose only the query while rejecting the corresponding legal
dedicated allocation path.

### Sync2 / timeline design gate for next slice

Actual host diagnostics report timelineSemaphore=1, synchronization2=1,
and maxTimelineSemaphoreValueDifference=UINT64_MAX. Guest feature exposure
remains zero until the following implementation and acceptance gates.

1. **Native capability and feature chain**: query per physical device
   VkPhysicalDeviceTimelineSemaphoreFeatures and
   VkPhysicalDeviceSynchronization2Features through a locally constructed
   native Features2 chain. Track native core promotion availability
   separately from actual native extension advertisement (timeline core
   1.2 or KHR; sync2 core 1.3 or KHR). Present the guest features only for
   implemented groups, with Properties2 enabled as required by guest
   extension dependencies. The actual requested feature chain drives the
   native device creation; use native core if the negotiated API permits,
   otherwise enable the explicitly detected native KHR extension and its
   KHR procs. Never enable all host features by default. Native session API
   currently 1.2 must be negotiated for native 1.3 core sync2. Reject
   duplicate/mismatched/unknown guest chain nodes; store the resulting
   immutable enabled device feature policy under the owner gate.

2. **Sync2 command group**: implement all six KHR entrypoints
   (PipelineBarrier2, SetEvent2, ResetEvent2, WaitEvents2, WriteTimestamp2,
   QueueSubmit2). Use bounded typed VkDependencyInfo snapshots, nested
   MemoryBarrier2/BufferMemoryBarrier2/ImageMemoryBarrier2 and 64-bit
   stage/access masks. Validate against the currently allowed resource
   domains, queue family ownership, layouts, event identities and
   image acquisition epoch before native recording. Do not blindly truncate
   64-bit checks to existing 32-bit masks; high-bit COPY/BLIT/RESOLVE/CLEAR
   and supported shader/host stage/access pairs need explicit semantic
   translation or actual native sync2 calls. SetEvent2/WaitEvents2 matching
   dependency and ResetEvent2 stage semantics must follow native event
   ordering, not be converted to empty fences. Preserve command poisoning,
   lifetime invalidation, successful-submit-only state transitions and
   actual query timestamp results.

3. **Submit2 common state**: refactor the existing legacy Submit at
   DirectVulkanDevice.Commands.cs into (a) independently validated legacy
   and Submit2 bounded snapshots and (b) a common command/resource, query,
   event, image epoch, mapped staging and fence state machine. Translate
   nested CommandBufferSubmitInfo authoritative wrapper and
   SemaphoreSubmitInfo typed handles; one queue/device profile, reject
   unsupported deviceIndex/deviceMask, flags and arbitrary pNext. Actual
   native QueueSubmit2 path with explicit feature enable when available.
   Validate before any host queue submit; retain native resources until
   actual completion; commit state and readback only then. Short-term
   synchronous path may accept only waits already proven satisfied, just
   as existing binary submit; never issue a native wait on a future guest
   signal while retaining the Vulkan owner gate.

4. **Timeline group**: GetSemaphoreCounterValueKHR, SignalSemaphoreKHR,
   WaitSemaphoresKHR must use real native timeline semaphores, typed
   separately from binary semaphore semantics. Validate creation
   SemaphoreTypeCreateInfo, initial value, max value difference, signal
   monotonicity, wait flags/arrays/values. Extend legacy submit's
   TimelineSemaphoreSubmitInfo (matching array counts) as well as Submit2
   value semantics. Android native-buffer acquire/release continues to
   accept only supported binary/fence types. Existing binary state cannot
   stand in for a timeline counter.

5. **Scheduler wait implementation**: immediate host counter-query fast
   path; unsatisfied host timeline waits suspend guest thread through
   existing ITaskAsyncRegistration/AsyncWaitQueue (see AsyncAcquire).
   Capture only authoritative owner/session/device/semaphore identities,
   immutable values, wait-any/all mode, timeout deadline and process
   cancellation, not guest pointers or native function pointers. Recheck
   actual counter on bounded kernel timer or native completion notification;
   release owner gate between checks, allow other guest CPUs to signal.
   Exact timeout/cancel and owner destruction, signal and retirement
   ordering; cancel registration exactly once. Eventually future GPU queue
   waits require true asynchronous submit/retire scheduler and dependency
   tracking; cannot use blocking WaitQueue under gate. Until supported,
   document constrained queue submission, not conformant timeline support.
   Test real stock loader and direct SMP semaphore create/counter values,
   signal→wait across guest threads, timeout, cancel/destruction, native
   GPU submit signal/wait and image/buffer results, negative type/feature/
   pNext cases, and shared-backing retirement unaffected. No feature
   advertisement until real semantics and complete group accepted.

### Second-slice acceptance

- Native Core 2464 PASS / 1 existing skip (8 added capability cases);
  Wayland 49 PASS; generator 10/10; compiler-free MSBuild passes.
- 30 promoted LP64 structure sizes/sTypes and reviewed offsets match
  official fixed headers. Native/SMP CLI build, native CLI publish,
  Browser Wasm publish and generated Native ANGLE GLES 3.0 probe pass.
- Native and SMP stock Android loader and four concurrent direct token/HAL
  GPU lifetimes exercise **all six** Copy2 commands; actual distinct
  destination images, overwriting the readback source with a sentinel before
  final read, validate 1024 red pixels after upload/copy/blit and 1024 green
  pixels after true native 4x MSAA resolve. Memory requirements2, bind2 and
  map2 still exercised. Invalid cyclic region chain poisons command.
- Native maintenance3 query returns supported for accepted layout which
  is then actually created/destroyed; reports false for guest cap exceeded.
  Properties2 chain returns clamped actual maintenance3 and driver identity.
- Existing token/HAL transfer, triangle/compute, sync, independent backing
  and stock actual three-frame GPU Wayland presentation/reacquire regressions
  pass. Original explicit opt-in and shared GPU resource epoch contract
  remain unchanged.

## Third promoted slice — native Synchronization2

The complete six-command VK_KHR_synchronization2 group is now available
inside the existing **restricted 1.0 guest profile**, only with Properties2
instance dependency and actual host support. Native capability is queried
per physical device using a native Features2 + Synchronization2Features
chain; admission requires the actual feature bit and either negotiated
native core 1.3 or actual advertised native KHR extension. Native device
creation enables only the explicitly requested bit. An enabled extension
with the bit false may resolve the guest thunk but cannot dispatch it.
A trusted host-only diagnostic `PODISH_KOSMICKRISP_API_CEILING=1.2` caps
the native instance API, forcing real KHR advertisement/enablement and
KHR native proc lookup on the same actual ICD; default negotiates up to
1.3, not above the real native instance API. It cannot select a driver
or fabricate capabilities. Seven synthetic policy cases verify lower
instance/physical API, extension and feature combinations.

All six commands have actual native semantics: PipelineBarrier2 accepts
bounded nested memory/buffer/image barriers, typed bound buffer ranges,
validated single-image layout transitions, ignored queue families and
epoch validation. 64-bit CLEAR/COPY/BLIT/RESOLVE and sampled/storage
access masks are explicitly checked for their supported stage/access
domains rather than truncated. Single-image private Android PRESENT
layouts are translated via the existing acquired backing path, never
passed to the native ICD as WSI layouts. Event2 accepts one memory barrier
per event (up to eight waits), exact matching earlier GPU set dependency
or actual host-set provenance; unknown, mixed, mismatched and unsatisfied
events are rejected without waiting for a future guest signal. Timestamp2
uses actual native timestamp query with a verified single stage. QueueSubmit2
validates typed nested commands, binary semaphores, native fence, device
mask/index, stage flags and no unknown pNext. Legacy and Submit2 share
the same resource/query/event/epoch validation, coherent mapping and
actual completion/readback state machine. No pending wait on future
guest signal is submitted. Unsupported broader barrier/resource/event
domains remain outside the profile; Timeline is not exposed.

Acceptance: actual stock Android loader on KosmicKrisp through both
native core 1.3 and actual KHR (native API ceiling 1.2), Native and SMP,
executes all six commands, high-bit stage barrier with image/buffer/memory
dependencies, GPU set/host set/wait/reset, native timestamp availability,
binary semaphore wait/signal and fence with 4096-byte exact GPU readback.
Direct HAL and token SMP each four concurrent lifetimes; reject false
feature dispatch, malformed feature bool, unknown high bits, mismatched
event dependency and unsatisfied event/semaphore waits. Existing
Copy2 1024 red + 1024 green pixel and maintenance3 path still pass.
Native-buffer stock probe with `PODISH_VK_STOCK_SYNC2_PRESENT=1` uses
actual QueueSubmit2 and sync2 PRESENT transition; three frames with
real consumer retire/reacquire and legacy presentation regression pass.
Generator 10/10, 38 structure layouts, native CLI build/publish, Wasm
publish, Core 2471 PASS/1 existing skip, Wayland 49 PASS. Timeline and
future GPU waits remain the next independent phase.

## Fourth promoted slice — genuine Timeline Semaphore

`VK_KHR_timeline_semaphore` v2 is now implemented within the restricted
guest profile, with all three extension commands, genuine native
semaphore creation and native submission values. It does **not** raise
the guest core version.

### Capability and marshalling

The extension is available only with the guest Properties2 dependency
and an actual native feature query indicating timelineSemaphore=1.
Native core 1.2 or actual advertised KHR extension is required; actual
`maxTimelineSemaphoreValueDifference` is queried and checked against
the mandatory native minimum. On the measured KosmicKrisp it is
UINT64_MAX, not a fabricated limit. Query and creation feature chains
accept the Sync2 and Timeline nodes once each, in either order, plus the
optional known Features2 root; unknown/duplicate/cyclic chains and
non-boolean enable values fail closed. Properties2 accepts the actual
Timeline properties node alongside driver and maintenance3 properties.
Native device creation builds its own local pNext chain with only the
explicitly requested supported features. A host-only diagnostic
`PODISH_KOSMICKRISP_API_CEILING=1.1` caps native instance negotiation
and exercises the actual KHR extension/procs for both Timeline and
Sync2; this never changes the actual ICD, raises the native API or
fabricates a capability. Default continues to negotiate native 1.3.

Timeline semaphores are separately typed from binary semaphores.
SemaphoreTypeCreateInfo is decoded from a bounded snapshot; the actual
timeline initial value is forwarded only on a timeline-enabled device.
GetSemaphoreCounterValue and SignalSemaphore operate on real native
timeline objects and counters: no maintained shadow counter. Signal
values must increase monotonically and respect the actual native value
difference limit including outstanding host waits. A binary semaphore
cannot be used as a timeline semaphore or vice versa; Android native
buffer acquire/release still accept only validated binary semaphores.

### Scheduler wait and lifetime

WaitSemaphores validates the exact owning device and bounded arrays
(up to 8 unique timeline semaphore tokens and copied 64-bit values),
and uses real native `vkWaitSemaphores` with timeout=0 for the ready
fast path. An unsatisfied nonzero/infinite guest timeout creates a
bounded managed wait registration, releases the Vulkan owner gate and
suspends that guest task. No native future wait is held in the driver
or on a blocked host thread. Actual native signals and completed native
queue submits reevaluate pending waits through another native zero-timeout
poll, implementing wait-any/all. Successful observed completion is
latched before scheduler latency; finite timeouts use monotonic
nanoseconds rounded up to scheduler milliseconds (bounded timer slices
for huge finite durations). Wakeup is a notification, not GPU authority.
No busy polling and no periodic timer for an infinite wait.

The pending registration captures only the owner/session/device identity,
immutable guest tokens/values, wait flags and deadline. Before resuming
it revalidates live ownership; no guest frame or native handle is held
as an unchecked pointer. Semaphore/device destruction, owner descriptor
close, device loss and task signal/retirement cancel registrations and
timers exactly once; canceled timer entries drop the captured callback.
A late signal still advances the actual surviving native semaphore but
cannot resurrect an old waiter. Guest task interruption or otherwise
invalid destruction returns an explicit bridge failure, not a fabricated
successful native wait. Unsupported non-async ioctl waits never block
the owner gate.

### Submit and remaining boundary

Both legacy QueueSubmit with the exact TimelineSemaphoreSubmitInfo
pNext and native QueueSubmit2 consume the same typed validation and
completion state machine. They accept mixed binary/timeline semaphores,
ignore binary values per the Vulkan semantics, and permit waiting then
signaling the same timeline semaphore if the signal value is strictly
greater and within the native limit. An accepted submission can contain
one validated primary command buffer or no commands (e.g. a genuine
semaphore-only native submit). Native fence, command resource lifetime,
image acquisition epoch, mapped staging, query/event and readback state
remain shared. Actual queue completion precedes notification; the
resuming guest caller reacquires the owner gate after coherent readback.

**Future GPU queue waits, asynchronous transfer slice.** The separate
[retirement contract](direct-vulkan-async-retirement.md) now admits bounded
FIFO timeline-only legacy/Submit2 submissions with commandless or unmapped
owned buffer/image transfer work, per-resource pending references, and
projected image layout/definition. The actual native fence drives retirement; future waits
remain in the managed queue until the real native counter satisfies them.
A first ready offscreen graphics path (single ordinary render pass,
static procedural draw and unmapped UBOs) shares native fence retirement
and exact descriptor/graphics reservations. General mixed binary,
complex graphics/compute, mapped staging and independent queue streams
remain unsupported asynchronously. The guest still reports restricted
Vulkan 1.0, not a complete conformant promoted feature set.

### Acceptance

- Stock Android 13 libvulkan, Native and SMP, actual KosmicKrisp core
  path and actual KHR path at host API ceiling 1.1: Timeline feature/
  property chain, initial counter, zero and finite timeout, cross-thread
  wait-all/wait-any with actual host signals, legacy Submit and Submit2
  mixed timeline/binary signals with 4096-byte exact GPU readback
  (including same timeline wait/signal), and real semaphore-only native
  queue signals all pass.
- Direct token/HAL Native and four concurrent SMP instance/device
  lifetimes pass; future queue waits outside the asynchronous domain, invalid
  feature and counter type, non-increasing signal and malformed legacy
  counts rejected. Real suspended finite wait cancels on semaphore
  destroy, device destroy, instance descriptor close and guest signal;
  late signal after cancellation succeeds only on the surviving object.
- Native Core 2515 pass / 1 pre-existing skip, Wayland 49 pass, generator
  10/10, 44 promoted LP64 structures/sTypes and reviewed member offsets
  verified against official fixed headers. Capability tests include
  native lower-version core/KHR/feature/limit conditions and deterministic
  deadline arithmetic including sub-millisecond and huge finite timeout.
- Existing Core draw/compute/transfer/event/query, Copy2 1024 red/green
  pixels, maintenance3, Sync2, stock PGR1 3-frame GPU presentation and
  actual retire/reacquire, 37×29 backing reimport GPU roundtrip with
  1073 green pixels preserved all pass; **PGR1 ABI unchanged**.

### Maintenance1/2 and dynamic rendering dependency gate

Actual maintenance1 native trim, negative static/dynamic viewport,
transfer query and out-of-pool memory semantics, plus maintenance2
view usage/point clipping and mixed depth/stencil layouts now advance the
restricted 1.0 profile. See [maintenance and rendering gates](direct-vulkan-maintenance-rendering.md)
for measured GPU results and pinned-registry dependency topology. Dynamic
rendering is not advertised: real multiview, RenderPass2 and depth/stencil
resolve remain required prerequisites while guest core is 1.0.

### Multiview and array resource gate

Native negotiated `VK_KHR_multiview` now implements the six-view minimum
and minimum instance index with actual whole-array resources, typed
render-pass masks and official validated ViewIndex shaders. Six actual
layer colors/geometry and noncontiguous-mask preservation passed through
stock Android loader. See [maintenance/rendering gates](direct-vulkan-maintenance-rendering.md).
The remaining standard dynamic-rendering dependencies are RenderPass2
and depth/stencil resolve. The guest remains a restricted Vulkan 1.0
profile; dynamic rendering remains unadvertised.

### RenderPass2 / depth-stencil resolve / dynamic rendering gate completed

Standard dependency topology is now implemented for the same restricted
guest Vulkan 1.0 profile: actual `VK_KHR_create_renderpass2`,
`VK_KHR_depth_stencil_resolve` and `VK_KHR_dynamic_rendering`; native
capability paths distinguish core promotion from actual KHR extensions.
The full dependency chain is checked at guest device creation; features
are enabled only when requested. RenderPass2 runs actual multi-view and
multi-subpass commands; depth/stencil resolve and dynamic rendering
execute real native GPU passes and readback checks. See
[maintenance/rendering gates](direct-vulkan-maintenance-rendering.md)
for supported attachment, synchronization, per-view and resolve domains
and explicit restrictions. Not Vulkan 1.1/1.2/1.3/1.4 conformance.

### Core 1.1 coverage audit and dedicated allocation

The generated [Vulkan 1.1 coverage matrix](direct-vulkan-core11-coverage.md)
covers all 28 added core commands, promoted groups, registry types and
conditional feature requirements. It explicitly tracks inherited mandatory
1.0 blockers (including robustBufferAccess and limits) and the core 1.1
SPIR-V/subgroup semantics. Run `python3 tests/vulkan/core11-coverage.py --check`.
Current known mandatory limits are not satisfied by the resource quotas.
Core version remains 1.0.

`VK_KHR_dedicated_allocation` v3 is now supported for the ordinary owned
buffer/image domain, requiring the guest Requirements2 extension and
native API >=1.1. At resource creation, actual native requirements2 queries
snapshot the preferred/required booleans and memory requirements before
masking unsupported memory type bits. Resources requiring dedicated
allocation cannot be created on a guest device without that extension.
Guest requirements2 accepts exactly one reviewed dedicated-requirements
output node for these owned resources. Imported PGR1 images retain their
private backing/ownership path.

Native allocation receives a translated dedicated node naming the exact
native resource, with exact native allocation size/type and single owned
unbound buffer or image, never guest-supplied handles or host pointers.
The immutable allocation-to-resource identity is checked at both legacy
bind and bind2, with offset zero, so it cannot be rebound to another
resource. Dedicated images cannot be mapped even before bind.
Normal owner teardown, quotas and pending resource checks remain in force.
The actual Bionic GPU probe allocates dedicated buffers and an image,
queries real dedicated requirements, binds them and verifies native
fill/copy and image readback. Direct negative cases include mismatched
size/type, crossing dedicated memory between buffers, malformed resource
identity, mapping a dedicated image, and missing extension dependency.

`VK_KHR_descriptor_update_template` v1: native core 1.1 create/destroy/update
entrypoints, with generated KHR thunks. Templates keep bounded guest
offset/stride metadata and a separate compact native layout, validating
each binding/type/range before creating the native template. At update,
all typed guest descriptor data is snapshotted and translated through the
existing buffer/image/sampler/view checks before one real native update.
Templates recognize identically-defined layouts independent of binding
order; owner and layout lifetimes are retained, and descriptor mutation
invalidates previously recorded command streams. The restricted profile
does not implement push descriptors, cross-binding spans, overlapping
destination entries or unrestricted descriptor indexing.

The GPU probe creates a two-entry template with guest offsets 24 and
128, array stride 64, updates an identically-defined reversed-layout set,
then copies each array element to a storage shader binding and dispatches
the actual native compute shader. Both distinct buffers' numeric readbacks
and untouched sentinels verify native state. Invalid offset/type and a
bad final payload element are rejected before native mutation, and
template updates invalidate previously recorded commands. This proves
storage-buffer consumption; other supported descriptor types reuse the
existing validated descriptor translation, not new sampled-image shader
support.

`VK_KHR_device_group_creation` v1 is now a real instance extension,
separate from the still-unimplemented device extension
`VK_KHR_device_group`. The trusted native host must report exactly
one physical device per actual native group, with a one-to-one match
to its actual physical enumeration. Otherwise this instance extension
is not advertised; no fake singleton partition of a multi-device native
group. A fresh enabled guest instance revalidates the actual groups.
The native group count/ordering/subset flag are preserved, with the
same authoritative guest physical tokens/wrappers as ordinary
enumeration. Count-only, truncated enumeration and reviewed output
headers are supported.

`VkDeviceGroupDeviceCreateInfo` accepts a legal single-member array
that must resolve through the same owner arena and match the requested
physical device and native group. Actual native device creation receives
a local translated member array and native group pNext. The bounded
device-create chain can combine this node with the reviewed feature
nodes, without accepting duplicate/unknown nodes. Count zero is the
ordinary no-explicit-group case. The direct tests reject foreign/bad
physical handles, two-device groups and malformed query pNext; actual
single-member groups are enumerated before ordinary physical-device
enumeration and their identities agree. Bionic token, SMP HAL, native
1.1 ceiling and stock Android 13 loader create group devices and execute
the full real GPU data plane (including dedicated allocation and
descriptor template shader consumption).

Device-group command/bind/submit/allocation flags, peer capabilities,
DispatchBase and WSI group modes remain a separate device-extension
slice. Do not advertise that device extension yet.

### Singleton device-group device extension

`VK_KHR_device_group` v4 now has genuine headless singleton semantics,
with `VK_KHR_device_group_creation` enabled, native singleton identity
validated, official shader validator present and native core 1.1 commands
available. The Android native-buffer/WSI profile does **not** advertise
this device extension, even when group creation is enabled: group present
capabilities, surface rectangles, swapchain group modes and acquire2 are
not implemented. The existing non-group PGR1 path remains unchanged.

Actual native `vkCmdSetDeviceMask` accepts only mask 1; command-buffer
begin and render-pass/dynamic rendering begin accept corresponding
singleton pNext nodes, full reviewed render area only. `vkCmdDispatchBase`
accepts one proven workgroup, including nonzero base up to actual native
limits with the native DISPATCH_BASE pipeline flag. The validator permits
the official SPV_KHR_device_group DeviceIndex builtin (singleton bound 0)
and compute WorkgroupId in the existing bounded shader profile. Direct
probe dispatches base (3,5,7) and verifies the native shader reads those
IDs plus DeviceIndex=0. No CPU implementation.

Memory flags and dedicated allocation chains can coexist. Group bind2
device-index arrays are checked (one index 0 or implicit default; no
split-instance images). Legacy submit supports group and timeline chains
together, validating exact counts, wait/signal index 0 and command mask 1;
immutable group semantics are retained in deferred submissions and actual
native pNext is recreated at native submit. Submit2 already supports
singleton index 0 and masks 0 or 1. Legacy and sync2 group dependency
flags are validated and forwarded; reviewed subpass dependencies may
also carry the group flag. Sparse binding remains disabled. No legal
singleton peer query exists: local and remote indices must differ, yet
only index 0 is valid. The standard peer symbol is present but invalid
calls leave caller output untouched and do not enter the driver.
See [Vulkan memory valid usage](https://docs.vulkan.org/spec/latest/chapters/memory.html)
and [device group extension interactions](https://docs.vulkan.org/refpages/latest/refpages/source/VK_KHR_device_group.html).

Real Bionic token, four concurrent Native SMP HAL, native effective 1.1
and stock loader probes exercise group allocation/bind, render scopes,
group timeline deferred retirement, native sync2 and nonzero dispatch
base with actual GPU readback. Invalid group masks, device indices,
submit counts, unflagged nonzero dispatch and shader without the enabled
extension are rejected. Existing PGR1 profile validates group device
extension absence and passes three-frame presentation.

Queue2 backend: on every native logical device creation, actual core 1.1
`vkGetDeviceQueue2` with flags zero, selected family and queue index zero
must return the identical actual native queue as legacy retrieval. The
reviewed LP64 request validator and authoritative guest queue wrapper
are shared by legacy retrieval and the future core 1.1 spelling.
Protected queues, unknown pNext and invalid family/index remain
unsupported. The core 1.1 guest symbol is intentionally **not** exposed
while the guest version is 1.0 (there is no promoted KHR alias).
The unit test checks the exact queue2 structure and negative domains;
the real GPU probes exercise the actual Queue2-retrieved native queue.

### External capability queries and virtual device identity

The three standard instance extensions
`VK_KHR_external_memory_capabilities`,
`VK_KHR_external_fence_capabilities` and
`VK_KHR_external_semaphore_capabilities` now use native core 1.1
queries and actual physical-device ID properties. The Properties2
instance dependency and individual native proc availability are checked.
The guest-ID query uses domain-separated stable UUIDs derived from the
actual native UUIDs, because this virtual GPU cannot be treated as a
native external-handle peer; Win32 LUID/node interop remains invalid.

This is capability discovery, **not generic external memory or sync
handle import/export**. Actual native core handle capability results are
intersected with the implemented guest domain (empty). Buffer feature
and export-from-imported bits are zero; queried-type self compatibility
is reported per the external memory property contract. Fence/semaphore
feature/export/compatibility bits are zero. Nonzero external image
handle types return FORMAT_NOT_SUPPORTED with zero image format bounds;
handleType zero behaves as the ordinary native image query and ignores
the external output node. Unknown/multi-bit handle types and unsupported
chains are rejected. No external device extension or raw host pointer/
host fd is exposed. PGR1 stays on its independent typed shared backing
and virtual sync lifecycle.

Actual host diagnostic via `probe-host-capabilities.py`:
KosmicKrisp M5 Max reports HOST_MAPPED_FOREIGN buffer IMPORTABLE (4),
compatible types 384, and SYNC_FD fence import/export features 3.
Both guest capabilities correctly report zero features, despite actual
positive native support. OPAQUE_FD external images return -11. The
measured snapshot is in `tests/vulkan/capabilities/kosmickrisp-external-m5-max-mesa-26.2.7.txt`.
See [Vulkan additional capabilities](https://docs.vulkan.org/spec/latest/chapters/capabilities.html).
The actual Bionic probes validate these query semantics, stable ID,
dependency and resolver gates, followed by native GPU readback. The
guest core version remains 1.0; native Queue2 retrieval is verified but
its new core name remains gated.

### Core robust buffer access (restricted shader profile)

Both base Features and Features2 report only the measured native
robustBufferAccess bit, without copying any unrelated native feature bits.
Device creation validates Boolean values and rejects unrelated requests,
and constructs its own VkPhysicalDeviceFeatures for the native driver
with precisely the selected bit. Features2 and pEnabledFeatures remain
mutually exclusive. The guest still advertises Vulkan 1.0.

Ordinary descriptor and native resource checks are unchanged. For a short
uniform/storage descriptor, the profile accepts a static, 16-byte member
shader only when the entire declared block fits in a small ordinary
dedicated owned buffer (offset zero, at most 4096 bytes, aligned range).
The descriptor remains short in the native API; the entire proven owned
buffer participates in staging/retirement and overlap checks. The
feature never grants access to other resources, imported backing, or
unproved dynamic indices. Core robustness does not universally guarantee
zero reads or discarded writes; see [Vulkan shader robustness](https://docs.vulkan.org/spec/latest/chapters/shaders.html).
The actual KosmicKrisp GPU probe reads a static member outside the short
descriptor but inside its dedicated buffer, obtaining zero in the
in-range destination with the other owned words unchanged. This is a
driver observation, not a promise of robustness2 or arbitrary shader
support. General vertex/descriptor access remains a core conformance
blocker outside this bounded profile.

Native token, SMP HAL (four concurrent instances), and stock Android
libvulkan GPU probes pass this shader readback and the existing promoted
GPU suite. Invalid Boolean and unsupported feature requests are rejected.

### Standard storage-buffer storage class

`VK_KHR_storage_buffer_storage_class` is now advertised only with the
trusted shader validator and a native 1.1+ session/physical device. No
extra native feature chain is necessary for the promoted capability.
SPIR-V 1.0 `SPV_KHR_storage_buffer_storage_class` modules using
StorageBuffer + Block follow the existing storage-buffer policy (one
static typed block, bounded vec4 members, compute stage, reflected read
and write ranges); Uniform + BufferBlock remains supported. The extension
must be enabled on the guest device, independent of native availability.
No runtime arrays, pointer escape, or unvalidated binding/member access
is introduced. The template probe uses a real StorageBuffer-class
SPIR-V 1.0 module and verifies both GPU outputs. The direct probe also
checks shader creation on a device without the extension returns
FEATURE_NOT_PRESENT.

16-bit storage remains disabled. Its 16-bit layout, typed access and
feature negotiation have not been implemented. Relaxed block layout
remains unadvertised: a trusted relaxed-layout validator alone would not
suffice without matching byte-range reflection and pipeline semantics.

### SPIR-V target negotiation and native subgroup capability

The pinned SPIRV-Tools library now supplies Vulkan 1.0 and Vulkan 1.1
contexts. A shader's target is bounded by the intersection of the
**guest API**, native instance API, and minimum native physical API.
The latter does not raise the guest's target. The 1.1 target accepts
SPIR-V versions 1.0–1.3 and delegates environment legality to the
official validator; 1.4+ is still rejected. The existing restricted
resource policy remains in force (including 16-byte member layout,
bounded aggregates, no arbitrary pointer or runtime array accesses).
No new guest API is exposed. The guest remains 1.0, and the direct
guest probe confirms higher-version modules are rejected even when
the storage-class extension is enabled.

Native subgroup discovery uses VkPhysicalDeviceSubgroupProperties,
checking subgroup size and actual compute-stage and BASIC operation
bits. The future core-1.1 shader policy permits only the small
GroupNonUniformElect compute case with constant Subgroup scope,
not other subgroup operations. This is not full basic subgroup
support: barriers, subgroup builtins, general invocation geometry,
and supported-stage coverage need further work. The query is not
advertised to the current 1.0 guest.

The same four test shader modules are validated by the pinned C#
host validator test (explicitly configure the trusted validator path)
and executed by the native-only `native-core11-shader-probe.c`.
On actual KosmicKrisp with a native Vulkan 1.1 instance:
subgroup size 32, supported stages 0x30 (fragment + compute),
operations 0x6ff; SPIR-V 1.1, 1.2, 1.3 compute readbacks passed, and
SPIR-V 1.3 subgroupElect returned the expected four values
17,22,25,30. The test does not use any guest escape API.

Reproduce native diagnostic:
```sh
clang -O2 -I"$VULKAN_HEADERS/include" tests/vulkan/native-core11-shader-probe.c -o /tmp/core11-shader
/tmp/core11-shader "$PODISH_KOSMICKRISP_LIBRARY"
```
The shader fixtures are test-only; the production ELF generator remains
Python-only. Core1.1 promotion is still blocked by the coverage matrix,
including inherited core 1.0 limits and unsupported resource domains.

### 16-bit storage (storage buffers only)

The standard `VK_KHR_16bit_storage` device extension is available when
Properties2 and storage-buffer storage-class dependencies are available,
the trusted validator is loaded, and the actual native Vulkan 1.1+
Features2 chain reports storageBuffer16BitAccess. Guest device creation
requires the class extension and mirrors only the requested supported
storageBuffer16BitAccess bit into its own native feature chain. The
other three feature fields (uniform-and-storage, push constants, shader
input/output) remain zero, even where the host reports true. No 16-bit
arithmetic feature/extension is advertised.

The bounded compute shader profile now reflects scalar/vector member
widths and offsets, including 16-bit components (2–8 bytes) and 32-bit vec4
members (16 bytes). The official validator enforces SPIR-V capability and
layout legality. Loads/stores must refer to an exact validated static
member of the descriptor block; the operation's reflected byte interval
uses that member's actual type width. No arbitrary pointer interpretation
or unbounded array indexing is added. The short-descriptor robustness
exception remains restricted to the previous 16-byte aligned profile.
All other descriptor ranges must cover the declared members. Staging
uploads/downloads exact owned resource intervals.

The real GPU probe runs a shader with a 16-bit vector load and vector
store, 32-bit arithmetic and a 16-bit scalar store, in an exact 18-byte
descriptor. It checks the results 103,106,109,114,0x4321 and unchanged
padding. The pinned validator test independently checks intervals
[0,8), [8,16), [16,18) and feature-disabled rejection. Actual Native
token, SMP HAL (native API ceiling 1.1), and stock Android loader pass.
Broader member/array layouts and other shader-stage domains remain
restricted; no claim of full feature CTS coverage or core 1.1 promotion.

### Relaxed block layout

`VK_KHR_relaxed_block_layout` has no feature bit or Vulkan command. It
is available with a trusted validator and native 1.1+ session/device,
and must be enabled for the Vulkan 1.0 guest. The pinned SPIRV-Tools
library supplies immutable options via spvValidatorOptionsCreate,
spvValidatorOptionsSetRelaxBlockLayout and spvValidateWithOptions; the
Vulkan 1.1 target uses its default relaxed layout rules. The options and
binary descriptors are host-owned, and no guest-supplied option or
native pointer is accepted. The ordinary Vulkan 1.0 environment
continues to reject the relaxed-only fixture.

The bounded static block profile supports 32-bit scalar and vector
members with actual widths (4/8/12/16 bytes), and scalar-aligned offsets.
The official validator determines legal layout, including vector
straddling, before the resource reflection checks. The existing 256-byte
block bound, 128-byte push bound, descriptor ranges and ownership
checks remain. Storage read/write staging uses exact intervals, uniform
blocks are read-only, and push data uses the existing checked command
snapshot. The robustness exception is confined to the old 16-byte
aligned member layout. Nested structures, dynamic/runtime array
resource indexing and arbitrary descriptor interfaces are still absent.

Native compute GPU readback verifies relaxed vec3 offsets 4 and 20 with
a 32-byte descriptor (results 5,10,17; sentinel and padding unchanged).
The actual stock Android loader also renders a triangle with vec3 at
offset 4 in both a uniform block and a push-constant block, obtaining
288 red/736 blue pixels. The same fixture is rejected without relaxed
layout and passes the official Vulkan 1.1 validator environment.

### Shader draw parameters

`VK_KHR_shader_draw_parameters` is now native-capability-gated on the
actual Vulkan 1.1 shaderDrawParameters feature and the trusted validator.
The Vulkan 1.0 extension has no guest command or feature struct: enabling
the extension requests the corresponding native core feature explicitly.
The core 1.1 feature-structure query/enable path remains gated by the
future core-version negotiation, not exposed on the 1.0 guest.

The bounded vertex profile accepts the DrawParameters capability,
SPV_KHR_shader_draw_parameters and scalar 32-bit BaseVertex, BaseInstance,
DrawIndex inputs only with the negotiated extension. These inputs do
not automatically prove any array index bounds. The prior draw and
indirect snapshot restrictions remain. A real multiview vertex shader
observes nonzero BaseInstance (134217727), actual InstanceIndex, zero
BaseVertex and DrawIndex in the supported draw domain, and changes
geometry accordingly. Wrong native values fail pixel-position checks
on six layers. The old ViewIndex/InstanceIndex shader remains in the
test alongside this new shader; disabled extension rejection is checked
with the pinned validator. No artificial draw parameter constants are
substituted.

### Core1.1 native subgroup basic follow-up

The core1.1-only shader policy now accepts scalar compute inputs
SubgroupSize, SubgroupLocalInvocationId, NumSubgroups and SubgroupId,
and a bounded subset of the standard subgroup barrier encodings:
constant subgroup execution/memory scopes, AcquireRelease buffer or
complete subgroup memory semantics. No dynamic scope, arbitrary
workgroup/device synchronization or unproved index is allowed. As
before, the shader must prove LocalSize 1,1,1 and the command domain
is one invocation. The native-only Vulkan1.1 GPU probe writes the actual
four builtins to an owned buffer, executes subgroup memory/control
barriers, then loads and copies that data to another member of the
same buffer. KosmicKrisp returns 32,0,1,0 (matching actual queried
subgroup size 32), with both members identical. This tests actual
execution in the single-invocation domain, not cross-invocation
barrier conformance.

The exact same SPIR-V1.3 module passes the pinned core1.1 validator and
reflects the 16-byte read/write intervals. It is rejected without the
subgroup capability or on the 1.0 guest. Full subgroup basic compute
and supported-stage semantics, multi-invocation memory ordering and
actual standard guest exposure remain blocked. No private API is added.

Next resource-limit work is ordered in
[direct-vulkan-core11-limits-plan.md](direct-vulkan-core11-limits-plan.md).
