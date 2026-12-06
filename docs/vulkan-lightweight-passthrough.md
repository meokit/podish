# Vulkan lightweight passthrough (Mode A)

Milestones 1–2 replace the former restricted Vulkan implementation with a
generated Vulkan 1.0–1.4 ABI bridge. The native KosmicKrisp driver owns Vulkan
semantics, command recording, validation of legal usage, GPU execution and
synchronization. There is no shadow graphics state machine, SPIR-V subset
validator, artificial resource budget, or software submission FIFO.

This is a **trusted, process-local** ICD bridge. Valid guest applications are
the intended clients; it is not a sandbox for arbitrary malicious GPU
commands. The bridge checks guest memory accesses, handles, structure and
pointer ABI, capability boundaries and lifetime. Optional host Khronos
validation is diagnostic, not a security boundary.

## Generation

The pinned Vulkan-Headers registry is updated explicitly, with its source SHA256
enforced by `update_vulkan_registry.py`. Normal builds consume only checked-in
JSON and Python standard library. Native AArch64 MSBuild directly embeds the full
token and HAL libraries and compiles `PassthroughVulkanGenerated.g.cs`; the old
generated host operation file and old runtime are gone.

```sh
python3 graphics/bridge/generate.py .tmp/libvulkan-podish.so --full \
  --passthrough-host .tmp/PassthroughVulkanGenerated.g.cs
python3 graphics/bridge/generate.py .tmp/vulkan.podish-direct.so --full --hal
```

The explicit whitelist excludes the blacklist and unreachable conditional
requirements (e.g. presentation commands in VK_KHR_device_group). Registry
metadata retains core and promoted structures for ABI auditing, but metadata
alone is not permission to expose a functionality. Existing wire opcodes
are retained; distinct core/extension spellings have distinct IDs. ProcAddr
functions are entirely guest-local. Their sorted relative-offset table is
searched by a compact AArch64 binary search. Local hits check the appropriate
instance/device capability and native resolver, without returning host pointers.

The ioctl frame has operation/result at word 0, descriptor at word 7, and the
first six arguments at words 1–6. Remaining arguments occupy words 8 onward,
rounded to an even word count. The HAL exports only HMI, with five RELATIVE
relocations and unchanged loader-owned dispatch wrapper layout.

## Runtime

- `DirectVulkanContext` translates generated calls in bounded scratch arenas
  (stack for synchronous calls; pinned ArrayPool slabs for larger or detached
  calls). Guest allocations callbacks are never forwarded. It preserves
  original output pointers and enumeration capacities. Unknown/unavailable
  input pNext nodes fail closed; unknown/unavailable output nodes are skipped.
  Chains are depth-limited to 64 and checked for cycles.
- `DirectVulkanHandleTable` issues 64-bit generation/slot tokens for
  non-dispatchable handles. The HAL dispatch arena is segmented, DONTFORK,
  and authoritative by session/address. Physical devices and queues reuse
  stable wrappers; destroyed command buffers recycle slots only after native
  retirement. Pool ownership is recorded for native bulk destruction.
- `DirectVulkanOverrides` negotiates actual API versions, extension dependency
  closure and enabled extensions. Core feature masking is limited to features
  without a transport (sparse, protected memory, capture/replay, host image
  copy, global priority). A requested masked feature returns
  VK_ERROR_FEATURE_NOT_PRESENT. Limits and remaining feature bits are native.
- `DirectVulkanMemory` internally enables VK_EXT_external_memory_host.
  HOST_VISIBLE alone does not imply that a resource can bind an imported
  host allocation: on KosmicKrisp optimal images cannot. A guest-only alias
  of an eligible native memory type represents importable memory; the
  compatible bit is added to requirements only for resources created with
  the corresponding internal external-memory ABI. Imported memory owns
  page-aligned anonymous shared backing, retained by the allocation and
  MappingBackedInode/VMA references. The ordinary type uses staging with
  explicit flush/invalidate/unmap; its guest HOST_COHERENT bit is cleared
  rather than promising coherence it cannot provide. An explicitly selected
  coherent import cannot silently degrade to noncoherent staging on import
  failure; the ordinary compatible type remains available. On Mesa 26.2.7
  M5 Max, measured transfer-only SRC|DST host-import buffers corrupted tight
  image readback after buffer-copy reuse; that exact combination uses the
  ordinary native/staging route. UBO and transfer-destination-only readback
  were verified with persistent direct mappings.
- `DirectVulkanWaits` submits native queue operations directly. Fence and
  timeline waits use a zero-timeout fast path and bounded native wait slices
  on a background thread. Queue/device idle calls have no native zero-timeout
  API and are dispatched to a dedicated background wait. Calls pin native
  objects; signals cancel the guest wait without allowing native use-after-free.
  On SMP the scheduler prepares native command-recording snapshots, then
  separate host workers invoke the ICD; no worker accesses guest MMU state.
  The ioctl completes only after its own native call returns. Descriptor close
  retires actual native work and destroys children in dependency order, or
  quarantines objects and backing after a bounded wait.
- `DirectVulkanNativeBuffers` is the PGR1 exception. The guest-native
  Android handle is parsed by the unchanged Pgr1Layout and imported through
  SharedGpuPrime. Private optimal images are copied to the PGR1 buffer by a
  native queue command, with PRESENT translated to an internal layout. An
  epoch is published only after its native fence completes; the virtual
  sync-file then signals. Reacquisition waits on both guest dependency and
  actual consumer retirement. The private native_buffer interface reports
  Android 13-compatible revision 7 (the pinned registry also has revision 8).
  The host platform WSI and generic foreign handles are not exposed.

## Configuration

The existing device and library paths and environment variables remain:
`/dev/podish-vulkan-direct`, `/run/podish-vulkan-direct/`,
`PODISH_KOSMICKRISP_LIBRARY`, `PODISH_DIRECT_VULKAN_HAL`,
`PODISH_DIRECT_VULKAN_NATIVE_BUFFER`, `PODISH_KOSMICKRISP_API_CEILING`
(1.1, 1.2, 1.3, or default 1.4). Explicit ceilings never fabricate a minor
or patch version. In the validation path, the ICD instance version is
queried directly in addition to the loader version.

`PODISH_VULKAN_VALIDATION=1` uses a temporary explicit ICD manifest, a host
loader (optional `PODISH_VULKAN_LOADER_LIBRARY`, default Homebrew or
/usr/local), and the standard Khronos validation layer (optional
`PODISH_VULKAN_LAYER_PATH`). The selected driver is still identified by
VK_DRIVER_ID_MESA_KOSMICKRISP; host-only debug-utils messages appear in the
host log. Validation is off by default.

## Security boundary and diagnostics

**Vulkan Validation Layers (VVL) are not a security boundary.** VVL is a
development-time diagnostic for Vulkan valid-usage requirements (VUIDs).
A successful run with zero VVL errors is evidence about the tested workload,
not a security audit or proof of either Vulkan conformance or safe processing
of arbitrary input. VVL is optional in both modes.

### Mode A — trusted guest, in-process native ICD (implemented)

Use Mode A for trusted guest applications and a trusted host ICD. Applications
are expected to follow Vulkan valid usage, including synchronization and
shader/resource lifetime rules. The emulation process and native driver
share an address space; the native driver remains responsible for Vulkan
semantics. The transport retains the following defensive checks even with
VVL disabled:

- Guest addresses are translated through the guest memory interface; native
  pointers, callbacks and function addresses are not supplied by the guest
  as host addresses. Generated layouts, checked lengths and arithmetic,
  bounded scratch allocation (256 MiB per call), output capacities and
  bounded/cycle-checked pNext chains protect the ABI translation boundary.
- Native handles are resolved through session-scoped, kind-checked and
  ownership-checked tables; non-dispatchable handles have generation IDs.
  Guest-writable dispatch wrappers are not authoritative. Native object
  and backing references are retained through detached calls and retirement.
- API and extension exposure is based on real host support and explicit
  policy. Device-extension dependencies use the lesser of the negotiated
  instance and physical-device versions, with enabled instance extensions
  available as alternative dependencies. Unsupported transports and features
  remain filtered. PGR1 remains a separately validated backing/epoch contract.

These are transport correctness and memory/lifetime defenses, not a complete
malicious-guest containment strategy. The bridge does not validate arbitrary
SPIR-V semantics, enforce global VRAM quotas, or guarantee progress of hostile
GPU workloads. It does not protect the host process against native ICD shader
compiler or driver vulnerabilities, or the host against Metal/kernel driver
vulnerabilities. A driver hang can require quarantining still-live objects
until process exit. Do not use Mode A to run untrusted guest GPU workloads.

### Mode B — isolated broker for untrusted guests (design only)

Mode B is a separate, future architecture, not a configuration switch of
the present bridge. The trust boundary would be an OS-isolated broker plus
a strictly validated IPC interface, rather than the in-process ICD.

- **Isolation:** launch a dedicated low-privilege broker for each isolation
  domain, owning its native device, handle tables, allocations and worker
  threads. Use a macOS Seatbelt sandbox with only the Metal/GPU services,
  IPC endpoints and shared-memory capabilities necessary for that broker.
  Deny ambient filesystem and network access; any immutable system/driver
  code loading needed for initialization is restricted to trusted host
  provisioning. The broker receives explicit capabilities, not guest-chosen
  paths or arbitrary host file descriptors. Keep secrets and unrelated
  emulator state outside the broker.
- **Protocol:** reuse the same pinned vk.xml generator to describe command
  IDs, scalars, array lengths and aggregate/pNext schemas in a versioned,
  fixed-width cross-process serialization protocol. Validate message
  sizes, offsets, counts, session IDs, handle generations and ownership
  independently on receipt, reconstruct native structures in broker memory,
  and return only serialized results. No native or guest virtual address
  is a cross-process capability. Batch vkCmd* records per command buffer
  to amortize IPC overhead while preserving order and call/recording
  dependencies; submit the resulting native command buffers to the driver,
  not a software GPU submission FIFO.
- **Shared backing:** pass only explicitly authorized, typed descriptors
  over IPC (e.g. Unix-domain socket FD transfer). Verify identity, size,
  permissions and lifetime of each backing. PGR1 linear backing and eligible
  HOST_VISIBLE allocations can use shared pages mapped on both sides,
  retaining zero-copy data access while keeping control messages and native
  pointers private. Preserve PGR1 epochs, fence publication and consumer
  retirement; do not publish a failed or incomplete frame.
- **Defense in depth:** optionally run spirv-val for structural shader
  validation, enforce per-domain GPU-memory and object quotas, bound IPC
  messages and outstanding work, and monitor responsiveness. Neither
  spirv-val nor VVL substitutes for process isolation. Kernel/Metal GPU
  driver vulnerabilities remain outside what a user-space sandbox alone
  can guarantee.
- **Failure:** on broker crash or watchdog timeout, fail closed: mark the
  affected device lost, complete pending calls with VK_ERROR_DEVICE_LOST
  where the API returns a result, invalidate the broker's handle generation
  and terminate/reap the broker. Close transferred descriptors and retire
  shared backing references safely. The OS reclaims all process-owned
  address-space and descriptor resources at exit, eliminating the need
  to keep a hung timeline wait quarantined in the main process. GPU/kernel
  resource reclamation still depends on OS/driver recovery; a kernel hang
  is not solved by a user-space broker. Any restarted broker is a new
  session, never a continuation using old handles.

No Mode B broker, protocol, sandbox profile or shader validator is implemented.

## Linux / Wayland reuse (design direction)

The same Python ELF generator, command metadata, resolver table and
VK_LOADER_DATA dispatch wrapper can serve an AArch64 Linux ICD with the
appropriate loader interface. A Linux native driver backend would negotiate
its own ABI profile, actual capabilities and platform policy. Presentation
can reuse PGR1 linear PRIME backing and Wayland zwp_linux_dmabuf_v1 imports,
including explicit fence/epoch ownership and consumer retirement. This is
a reuse path, not a claim that a Linux ICD or generic external-memory WSI
is implemented by this macOS/Android bridge.

## Gate checks

```sh
(cd graphics/bridge && python3 -m unittest discover -p 'test_*.py' -v)
python3 tests/vulkan/verify-passthrough-abi.py /path/to/pinned/Vulkan-Headers/include
python3 tests/vulkan/verify-passthrough-generated.py --dotnet ./.tmp/dotnet12-sdk/dotnet
python3 graphics/generate.py --check
./.tmp/dotnet12-sdk/dotnet build Podish.Cli -c Release -p:FiberishSkipNativeBuild=true
./.tmp/dotnet12-sdk/dotnet build Podish.Cli -c Release -p:FiberishSkipNativeBuild=true -p:FiberAArch64Smp=true
./.tmp/dotnet12-sdk/dotnet build Podish.Core -c Release -p:FiberishForceBrowserWasm=true -p:FiberishSkipNativeBuild=true
./.tmp/dotnet12-sdk/dotnet test Podish.Wayland.Tests -c Release -p:FiberishSkipNativeBuild=true
./.tmp/dotnet12-sdk/dotnet test Fiberish.Tests -c Release -p:FiberishSkipNativeBuild=true \
  --filter 'FullyQualifiedName~Pgr1|FullyQualifiedName~SharedGpu|FullyQualifiedName~DirectVulkan'
tests/vulkan/run-passthrough-acceptance.sh CLI_DLL SMP_CLI_DLL ANDROID13_ROOTFS ICD_LIBRARY VULKAN_HEADERS_INCLUDE
```

The acceptance script uses the real Android 13 loader and selected ICD,
asserts 8300 wrapper allocation/reuse, capability and resolver behavior,
2560x64 rendering, multiple viewports, persistent coherent pixels,
descriptor templates, push constants, native timeline waits, native SMP
recording overlap, zero standard VVL errors, abnormal retirement and bounded
quarantine. PGR1 presentation remains separately exercised using
`run-android-vulkan-loader.sh` with the native-buffer, color, present and sync2
flags plus the real gralloc and compositor libraries.

### Imported backing ownership

An imported Vulkan allocation keeps its own open-file reference for the
allocation lifetime. Each direct guest mapping transfers a separate
`MmapHold` reference to the VMA. Releasing a mapping does not close the
allocation's owner file. The shared anonymous GPU backing removes its
aliases on the final open-file close, not on a mapping-hold close; mapping
references continue to protect the backing until normal teardown.

`SharedGpuMappedInodeTests` checks ordinary repeated map/unmap ownership
and owner-close-before-unmap ordering. This fix is intentionally separate
from experimental native mapping diagnostics and deferred allocation
retirement. Neither of those experimental mechanisms is required by the
ownership contract above.
