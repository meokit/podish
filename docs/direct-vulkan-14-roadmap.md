# Direct Vulkan 1.4 roadmap — first promoted extension slice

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
