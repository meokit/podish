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

## Mode B (design only)

An untrusted broker would isolate native GPU execution in a separate process
with independently owned handle/memory tables, policy enforcement, a bounded
IPC protocol, and failure/restart handling. It cannot simply share host
pointers or the trusted Mode A arena. No such broker, IPC process, or
untrusted-mode claim is implemented here.

## Gate checks

```sh
(cd graphics/bridge && python3 -m unittest discover -p 'test_*.py' -v)
python3 tests/vulkan/verify-passthrough-abi.py /path/to/pinned/Vulkan-Headers/include
python3 tests/vulkan/verify-passthrough-generated.py --dotnet ./.tmp/dotnet12-sdk/dotnet
python3 graphics/generate.py --check
./.tmp/dotnet12-sdk/dotnet build Podish.Cli -c Release -p:FiberishSkipNativeBuild=true
./.tmp/dotnet12-sdk/dotnet build Podish.Cli -c Release -p:FiberishSkipNativeBuild=true -p:FiberAArch64Smp=true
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
