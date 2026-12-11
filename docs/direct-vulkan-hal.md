# Generated Android HAL experiment

> **Current backend policy:** Only the pinned, packaged KosmicKrisp host ICD is
> supported. Historical multi-driver results below describe earlier experiments,
> not supported configurations. Use `PODISH_KOSMICKRISP_LIBRARY`; see
> [host Vulkan build and selection](host-vulkan-apple.md).

> Historical milestone record. Previous transport/fallback comparisons are
> evidence from that stage, not current options. Current configuration and
> removal status: [host Vulkan and compositor](host-vulkan-apple.md) and
> [Android WSI](direct-vulkan-android-wsi.md).

The existing ordinary Vulkan token bridge and Venus default remain unchanged.
This is an opt-in HAL personality following [the HAL design](direct-vulkan-hal-design.md).

**Stage 6f update:** the original stage-5 stock loader blocker described
below is resolved for the bounded core profile. The actual Android 13
loader creates a device and runs native transfer and triangle draw with
readback on two drivers; see [core device dispatch, stage 6f](direct-vulkan-core-device.md).
This is still an experimental fixture, not full Vulkan conformance.

[Stage 7a Android WSI experiment](direct-vulkan-android-wsi.md)
adds capability-gated transfer-only Android native buffers and
actual GPU producer-to-Wayland compositor presentation, not a
complete ANativeWindow swapchain or production WSI implementation.

## Module ABI and open/close (stage 5A)

Native AArch64 builds generate and embed `vulkan.podish-direct.so` using the
same Python-only generator/MSBuild target as the existing bridges. Set
`PODISH_KOSMICKRISP_LIBRARY` to a trusted native Vulkan driver and
`PODISH_DIRECT_VULKAN_HAL=1` before container startup to mount the read-only
experimental HAL file at `/run/podish-vulkan-direct/vulkan.podish-direct.so`.
No Android property, `/vendor` HAL selection, Venus or ANGLE default changes.

The generated ELF exports only the LP64 248-byte `HMI` data symbol, with
Android hardware/module tags, versions, `vulkan` ID, name/author and method
table. Five symbol-zero `R_AARCH64_RELATIVE` relocations initialize the
module's guest string/method pointers and open function, exclusively in RW
ELF data. Bionic's loader performs the relocations. No imports, native host
pointers or external guest compiler/linker. Existing token and GLES ELF
bytes are unchanged.

The small open veneer checks its own module address and `vk0` ID, opens a
CLOEXEC guest fd and sends a fixed request. C# allocates a guest-owned
144-byte `hwvulkan_device_t` plus private routing fd, initializes tag/version,
preflights output, and returns the guest address. The veneer writes only
fixed local guest ELF function addresses and the module pointer. Close
validates exact owner, actual fd file identity and record address; successful
close removes the session before closing the fd. Raw fd release also removes
the session. HAL control descriptors are separate from instance descriptors.
Scope-specific global discovery uses a temporary descriptor. At the stage
5A commit, other Vulkan calls fail closed, not token handles masquerading
as dispatch pointers; stage 5B implements their wrapper path below.

One anonymous private DONTFORK 256-KiB arena per guest address space is
allocated lazily (at most 64 concurrently retained arenas, at most 8192
32-byte slots or their larger record equivalents per arena). Allocation is
monotonic, slots are never reused within the address space, including after
fd release. This prevents stale addresses from aliasing a new live record
if descriptors are recycled. Original VMA identity, extent, owner memory
identity and DONTFORK are checked. All actual bytes are emulator-owned guest
memory. Arena is retained until process memory release/exec or bridge teardown,
not native driver memory; exhausted arena fails closed. Per-session state
remains under the existing lifetime/SMP gate.

### Stage 5A validation

On Apple M5 Max, test-only C checks against the actual local Mesa 26.2.7
`include/android_stub/hardware/hwvulkan.h` confirm LP64 module/device sizes,
field offsets, tags and versions. `llvm-readelf` shows HMI OBJECT and exactly
five RELATIVE relocations as above. Python-only `GenerateGraphicsBridge`
with PATH containing Python and sh passed, seven structural tests passed,
HAL deterministic SHA-256 `3b5874aeac2a59c01a7d0230a4824f12c2495562695b2642c482ffff8acf04a5`;
old token SHA-256 unchanged `0492d595a6c6633b015d07ee23950e060b10b835acda21fa637af37c67071cc1`.

The real Android 13 Bionic loader explicitly dlopens the mounted HAL,
resolves HMI, validates relocated module fields, opens and closes independent
records, invokes the actual enumeration function, checks callback addresses,
invalid output/id, wrong fd/owner, stale close and abandoned descriptor.
Native and 4-vCPU/4-pthread runs pass (96 overlapping device lifetimes).
This is not yet the stock Android Vulkan loader's instance/device path.

```sh
PODISH_VK_HAL_MODULE=1 tests/vulkan/run-direct-bridge.sh \
  /path/to/Podish.Cli.dll /path/to/android13-rootfs /path/to/native/vulkan/library /path/to/Vulkan-Headers/include
# Add PODISH_VK_SMP=1 with SMP CLI.
```

## Dispatchable Vulkan object wrappers (stage 5B)

The HAL personality now uses the same real C# Vulkan operations as the
ordinary bridge. Its generated veneers use requests `0xc0405057` / `0xc0605057`
(compact/extended) instead of the token personality's `...56` requests.
Global discovery and instance creation open CLOEXEC descriptors; borrowed
operations load only the guest routing fd at wrapper offset 16 and pass
**the guest wrapper address itself** in the first argument. The generated
host inventory derives its first dispatchable parameter kind from the
same symbol table (Instance, PhysicalDevice, Device, Queue, CommandBuffer).
The HAL control session, HAL instance session, temporary discovery session
and ordinary token session are explicitly separate modes. Mixing their
requests is rejected; HAL requests are disabled unless host opt-in is set.

The C# host returns a 32-byte guest-owned slot for each dispatchable object:
loader magic at offset 0, opaque diagnostic token at 8, guest routing fd at
16, remaining bytes zero. No native pointer. The first word can be replaced
by the actual Android loader. The host never reads any of those writable
fields for authorization. Each HAL ioctl verifies:

- The actual guest fd's `LinuxFile` identity matches the passed descriptor;
  the file description's owner is the current guest process, not a forked
  child or an unrelated session.
- The original address-space and arena VMA identity/extent, private
  anonymous RW and DONTFORK settings remain valid.
- The **exact guest address** is in that session's authoritative typed
  wrapper map and its internal token still belongs to a live object of
  the required kind. The host translates this token only inside its frame
  snapshot, then uses the existing device/command/resource ownership checks.
  Changing the guest dispatch/token word doesn't change ownership. Changing
  a routing fd to a foreign session fails the address check.
- Nested `VkSubmitInfo.pCommandBuffers` and `vkFreeCommandBuffers` arrays
  are snapshotted and translated in C#, not treated as native pointers or
  guest-provided internal tokens; they must also match the owning logical
  device/pool. Non-dispatchable handles and other parameter marshalling
  remain the validated token path.

Instance/device/command creation preflights output and rolls native handles
back on failed wrapper/output writes. Physical and queue wrappers are stable
on repeat queries. Destroying an object, pool, device or instance removes
native live membership; stale slots cannot dispatch and are never reused,
even if a descriptor is recycled. Session maps are bounded by the arena
quota and retire with the file description. A modified/remapped VMA is not
replaced in the same address space. Raw fd close destroys native resources
using the previous ordered teardown path; the guest arena is retained
monotonically until address-space retirement to prevent stale address alias.

Stage 5B adds three small real queries: `vkGetPhysicalDeviceSparseImageFormatProperties`
(empty list because no sparse features are exposed), `vkEnumerateDeviceLayerProperties`
(empty list because no driver layers exist), and `vkGetImageSparseMemoryRequirements`
(empty list for owned non-sparse images; other handles rejected). These
are real API results, not success stubs for unimplemented resource commands.
The original operations/frame/handle ABI is preserved; both personalities
now have 67 Vulkan names including the two proc resolvers. The ordinary
ELF bytes change only additively with the three new queries. The HAL ELF
still only exports HMI as its dynamic object symbol and uses five RELATIVE
relocations. Final deterministic SHA-256 values:

- Ordinary token DSO: `844bdbe79ece3a394993232b44577713494abc630dac85881b5f9860bdf10cd5`
- HAL DSO: `8329a2edf115cf607b3db79782272f95138e68d7bec053bfa704851978832f92`

### Direct HAL resource and SMP acceptance

On Apple M5 Max, both MoltenVK and KosmicKrisp passed the explicit Bionic
HMI/wrapper probe, including all five dispatchable handle kinds, memory
bind/map, command allocation and nested submission/free, and real GPU
image clear/copy and both validated shaders. The two shader programs
again read back 288 red/736 blue and 128 green/896 blue pixels respectively.
The probe changes loader and diagnostic token words, tries a foreign
routing fd, wrong-kind and duplicate nested command wrappers, tries an
old internal token where a wrapper is required, checks DONTFORK via
child mincore and owner-gated raw ioctl, and checks VMA flag mutation
invalidates the original arena. Four-vCPU/4-pthread runs also pass,
including raw close with live command/graphics/memory descendants.

```sh
# Direct HMI and wrapper tests; no stock Vulkan loader involved in these.
PODISH_VK_HAL_WRAPPERS=1 tests/vulkan/run-direct-bridge.sh \
  /path/to/Podish.Cli.dll /path/to/android13-rootfs /path/to/host/vulkan/library /path/to/Vulkan-Headers/include
# Configure the trusted pinned SPIRV-Tools validator as in direct-vulkan-draw.md.
PODISH_VK_HAL_WRAPPERS=1 PODISH_VK_DRAW=1 PODISH_VK_SMP=1 tests/vulkan/run-direct-bridge.sh \
  /path/to/aarch64-smp/Podish.Cli.dll /path/to/android13-rootfs /path/to/host/vulkan/library /path/to/Vulkan-Headers/include
```

The legacy token-path two-shader/transfer tests pass in native and SMP
configurations on both drivers. Native Core: 2452 PASS, 1 skip, 0 fail;
Native generated/legacy i386 GLES 3.0, Venus UAPI and failed-direct-library
fallback all pass. Wasm Release publish and actual Chrome generated/legacy
WebGPU ANGLE pass (both guest processes exit zero; 540×320 sampled center red,
background RGB 32,64,128 generated / blue legacy). Seven structural
generator tests and Python-only MSBuild target pass. Native/wasm managed
builds reused existing baseline fibercpu artifacts, not a fresh native
recompile.

## Actual stock Android 13 Vulkan loader: partial pass, device blocker

The separate `tests/vulkan/run-android-vulkan-loader.sh` fixture copies the
actual 43-library dependency closure of the extracted Android 13
`/system/lib64/libvulkan.so` (including actual libhardware/libvndksupport),
Bionic loader and C runtime into a temporary root. The generated HAL is
placed there as `/vendor/lib64/hw/vulkan.podish-direct.so`. The probe uses
real Bionic `__system_property_area_init` and `__system_property_add` with a
minimal test-only PropertyInfoArea v1 metadata record to set
`ro.hardware.vulkan=podish-direct`. It uses `LD_LIBRARY_PATH` in the isolated
fixture because no Android linker namespace config is present;
actual libvndksupport reports current-namespace fallback. There is no
interposition, replacement libvulkan, fake driver, host source rootfs write,
production property manipulation, or Android init/HWC selection change.
Using no property first produced a null-driver instance with no physical
devices (not accepted as success); actual AOSP `driver.cpp::LoadDriver`
selects `ro.hardware.vulkan` or `ro.board.platform`, so a fixture property
is required. The subsequent real loader selected the HAL and initially
reported missing `vkGetPhysicalDeviceSparseImageFormatProperties`; the
legitimate no-sparse query above resolved that blocker.

**Actual final behavior on both MoltenVK and KosmicKrisp:**

```text
PASS: real Bionic property area selects fixture HAL
PASS: stock Android 13 libvulkan.so loaded
stock vkCreateInstance
0
PASS: stock vkCreateInstance
Apple M5 Max
PASS: stock physical enumeration, properties, loader-written dispatch words and empty sparse format query
[71 missing dev proc: ... diagnostics from actual stock libvulkan]
stock vkCreateDevice
-3
BLOCKED: stock logical device creation
PASS: stock failed device dispatch cleanup permits instance destruction and closes fd
stock probe exit=7
```

The real stock loader overwrites the initial magic with its own nonzero
instance/physical-device dispatch words; queries still resolve correctly.
The native HAL logically creates a host device/guest wrapper, then the stock
loader fails its unconditional Vulkan 1.0 device dispatch-table setup and
rolls that device back (as in AOSP `frameworks/native/vulkan/libvulkan/api.cpp`
`InitDispatchTable` and `api_gen.cpp`). After the failed call the stock
instance can be destroyed and its private descriptor is closed, as tested.
**Stock `vkCreateDevice` does not succeed.** The fixture intentionally exits
7 at this blocker; this is not standard Vulkan loader/device compatibility.

The actual loader logs exactly these **71 missing core device entry points**,
regardless of enabled optional features. The following are the observed
names, grouped by subsystem (not a proposal for no-op stubs):

- Allocation and sparse memory (2): `vkGetDeviceMemoryCommitment`, `vkQueueBindSparse`.

- Fences, semaphores, events, query pools (15): `vkCreateFence`, `vkDestroyFence`, `vkResetFences`, `vkGetFenceStatus`, `vkWaitForFences`, `vkCreateSemaphore`, `vkDestroySemaphore`, `vkCreateEvent`, `vkDestroyEvent`, `vkGetEventStatus`, `vkSetEvent`, `vkResetEvent`, `vkCreateQueryPool`, `vkDestroyQueryPool`, `vkGetQueryPoolResults`.

- Resource views, subresource and pipeline/cache/sampler (11): `vkCreateBufferView`, `vkDestroyBufferView`, `vkGetImageSubresourceLayout`, `vkCreatePipelineCache`, `vkDestroyPipelineCache`, `vkGetPipelineCacheData`, `vkMergePipelineCaches`, `vkCreateComputePipelines`, `vkCreateSampler`, `vkDestroySampler`, `vkGetRenderAreaGranularity`.

- Descriptor sets/pools/layouts (8): `vkCreateDescriptorSetLayout`, `vkDestroyDescriptorSetLayout`, `vkCreateDescriptorPool`, `vkDestroyDescriptorPool`, `vkResetDescriptorPool`, `vkAllocateDescriptorSets`, `vkFreeDescriptorSets`, `vkUpdateDescriptorSets`.

- Recording, dynamic state, draw/dispatch, transfers, synchronization and queries (35): `vkCmdSetViewport`, `vkCmdSetScissor`, `vkCmdSetLineWidth`, `vkCmdSetDepthBias`, `vkCmdSetBlendConstants`, `vkCmdSetDepthBounds`, `vkCmdSetStencilCompareMask`, `vkCmdSetStencilWriteMask`, `vkCmdSetStencilReference`, `vkCmdBindDescriptorSets`, `vkCmdBindIndexBuffer`, `vkCmdBindVertexBuffers`, `vkCmdDrawIndexed`, `vkCmdDrawIndirect`, `vkCmdDrawIndexedIndirect`, `vkCmdDispatch`, `vkCmdDispatchIndirect`, `vkCmdCopyImage`, `vkCmdBlitImage`, `vkCmdCopyBufferToImage`, `vkCmdUpdateBuffer`, `vkCmdClearDepthStencilImage`, `vkCmdClearAttachments`, `vkCmdResolveImage`, `vkCmdSetEvent`, `vkCmdResetEvent`, `vkCmdWaitEvents`, `vkCmdBeginQuery`, `vkCmdEndQuery`, `vkCmdResetQueryPool`, `vkCmdWriteTimestamp`, `vkCmdCopyQueryPoolResults`, `vkCmdPushConstants`, `vkCmdNextSubpass`, `vkCmdExecuteCommands`.

Reproduce (test-only LLVM readelf, Clang/LLD, and actual extracted Android 13 libs):

```sh
tests/vulkan/run-android-vulkan-loader.sh \
  /path/to/Podish.Cli.dll /path/to/android13-rootfs /path/to/host/vulkan/library /path/to/Vulkan-Headers/include
```

The next gate is real supported semantics for the mandatory core device
functions and device-dispatch initialization, without advertising features
not implemented. WSI, Android native buffers, gralloc/AHB, sync-FD, HWC,
standard namespace/property integration in a fully booted Android and
asynchronous/zero-copy resource support remain separate future work.
Venus remains the default application driver and WebGPU ANGLE remains the
browser path. The experimental HAL is not installed into the Android HAL
selection path by Podish.

Stage 6a follow-up: [core device dispatch progress](direct-vulkan-core-device.md)
adds real synchronization/query/cache/sampler operations. The above 71-name
list is the stage-5 baseline; latest stock loader diagnostics have 47 missing
procedures, documented separately.
