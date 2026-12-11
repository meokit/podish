# Generated native Vulkan bridge (experimental)

> Historical restricted implementation: superseded by [Vulkan lightweight passthrough](vulkan-lightweight-passthrough.md).

> **Current backend policy:** Only the pinned, packaged KosmicKrisp host ICD is
> supported. Historical multi-driver results below describe earlier experiments,
> not supported configurations. Use `PODISH_KOSMICKRISP_LIBRARY`; see
> [host Vulkan build and selection](host-vulkan-apple.md).

This is an opt-in AArch64 guest resource/discovery and headless transfer prototype. It calls ordinary
host Vulkan entry points directly. The original token bridge
**is not** a complete Vulkan implementation, an Android hardware module, a
Vulkan loader/ICD. The later stock Android HAL is documented separately.
The third stage adds a restricted real GPU transfer data plane; see
[Native Vulkan headless data plane](direct-vulkan-data-plane.md) for
staging semantics and acceptance. The fourth stage adds
[offscreen image clear and real graphics draw](direct-vulkan-draw.md),
with 64 exported functions and a strictly limited shader/pipeline subset.

## Build and select

On a native host build that includes AArch64 guests, `Podish.Core.csproj`
runs `graphics/bridge/generate.py` at build time. It creates
`libvulkan-podish.so` and matching C# operation constants in the intermediate
directory, embeds the ELF as a managed assembly resource, and does not rewrite
unchanged generated outputs. The generator requires only Python 3's standard
library; override the executable with `-p:GraphicsBridgePython=/path/to/python3`.
There is no guest compiler, assembler, linker, Android NDK, or bundled prebuilt
guest ELF involved in this generation step. Podish's normal native host build
requirements are unchanged.

```sh
dotnet build Podish.Cli -c Release
export PODISH_KOSMICKRISP_LIBRARY=/absolute/path/to/PodishKosmicKrisp.framework/PodishKosmicKrisp
dotnet Podish.Cli/bin/Release/net12.0/Podish.Cli.dll run --rm \
    --rootfs "$rootfs" -- /path/to/explicit-bridge-client
```

The host environment variable selects a trusted **host** library, not a guest
file. To enable shader creation, also configure the
[pinned host SPIRV-Tools validator](direct-vulkan-draw.md#trusted-shader-validator);
without it, shader module creation fails closed while transfer/image clear
remain available. Use the
`PodishKosmicKrisp.framework/PodishKosmicKrisp` binary produced by
`scripts/apple/prepare-kosmickrisp.sh`. The bridge uses the ICD resolver
directly and verifies VK_DRIVER_ID_MESA_KOSMICKRISP on all physical devices
at startup. Other drivers and the system loader are not supported. No host
driver is downloaded or chosen by guest code.

When enabled, Podish mounts the embedded ELF read-only at
`/run/podish-vulkan-direct/libvulkan-podish.so` and registers
`/dev/podish-vulkan-direct` (240:2). An AArch64 client explicitly loads it
with `dlopen` and obtains `vkGetInstanceProcAddr` with `dlsym`, or links
directly against its exported functions. Podish does not set
`LD_LIBRARY_PATH`, replace Android's `libvulkan.so`/HAL, install an ICD
manifest, or change the existing graphics HAL selection.

Unset the host variable to disable the direct driver. A configured but
unavailable driver is an error; no legacy renderer or per-call fallback
exists. The bridge is compiled out of browser and i386-only builds;
WebGPU ANGLE retains its existing browser transport. Current stock
Android loader/HAL and native-buffer support are described in
[Android WSI](direct-vulkan-android-wsi.md).

## Wire ABI and ownership

The [symbol inventory](../graphics/bridge/abi.py) describes each supported
entry's opcode, AAPCS64 argument count, descriptor lifetime and resolver
scope. The ELF writer emits PIC AArch64 instructions, a dynamic symbol
table/SysV hash, RX and RW PT_LOAD segments aligned to 16 KiB, and a
non-executable stack. It uses no dynamic imports or relocations. The
two proc-address entry points return only the address of a matching
**guest** function within the generated ELF.

A call uses one synchronous Linux ioctl on a guest-owned file descriptor.
The request `0xc0405056` uses a 64-byte little-endian frame:

| Word | Input | Output |
|---|---|---|
| 0 | Operation | Signed Vulkan result |
| 1–6 | Up to six integer-register arguments (including guest pointers); unused words zero | unchanged |
| 7 | Guest descriptor selected by the thunk | unchanged |

A nonzero syscall status maps to `VK_ERROR_INITIALIZATION_FAILED`; the
native Vulkan result travels separately in word 0. Global discovery queries
open and close a temporary descriptor. Instance creation opens a CLOEXEC
descriptor; if creation succeeds, its lifetime is tied to the instance.
All subsequent operations derive the descriptor from the low 32 bits of
a bridge-owned opaque token and use one ioctl, with no open/close per call.
Instance destruction closes that descriptor only after host-side success.

The high bits of a token are a never-reused ID within the container.
Tokens are not Vulkan driver pointers. The file description owns one
instance, a stable physical-device enumeration, a table of logical devices
and per-device buffer tables. The first ioctl binds the session to its
guest process; inherited descriptors cannot dispatch from a different
process. Close or container teardown destroys command pools, buffers, memory,
then devices and the instance (see the data-plane document for rare
wait-failure handling). Explicit instance destruction refuses to destroy an instance
with live devices. Bounds are 32 live instances per container, 64 physical
devices per instance, 256 queue families, 8 logical devices per instance,
64 buffer objects per device, and 16 MiB per buffer object.

The C# adapter snapshots the frame and reads guest structures through
`CopyFromUser`, checking null/range limits, structure type, flags, counts,
queue family/priority and relevant enum masks. It rejects pNext chains,
allocation callbacks, layers, extensions, and unsupported enabled features.
Every native object passed to a driver was obtained from the corresponding
host call and resolved through the owning session and object type. Native
input structs are reconstructed from checked scalars and host-owned pointers.
Fixed-size outputs use zero-initialized, bounded host stack buffers and
`CopyToUser`, never pass a guest virtual address as a host address, and
creation failures roll back host handles where possible. Guest app/engine
names are ignored, not dereferenced. There is no arbitrary host function
address or unrestricted native symbol lookup on the wire.

Vulkan structure data is copied through the existing synchronous guest-memory
path. The headless transfer slice uses guest-owned staging only; it does not
map driver-owned pages into a guest or accept a guest synchronization object. Do not advertise it to arbitrary
applications as a supported driver.

## First-stage coverage (historical)

The initial ELF exported the following 18 entry points; the third-stage
39-entry inventory is documented in the [headless data plane](direct-vulkan-data-plane.md).
See the [fourth-stage offscreen graphics](direct-vulkan-draw.md) for current
64-entry coverage.

- Global: `vkGetInstanceProcAddr`, `vkEnumerateInstanceVersion` (reports
  1.0), `vkEnumerateInstanceLayerProperties`,
  `vkEnumerateInstanceExtensionProperties`, `vkCreateInstance`.
  No layers or instance extensions are advertised.
- Instance/physical device: `vkDestroyInstance`,
  `vkEnumeratePhysicalDevices`, `vkGetPhysicalDeviceProperties`,
  `vkGetPhysicalDeviceFeatures`, `vkGetPhysicalDeviceMemoryProperties`,
  `vkGetPhysicalDeviceQueueFamilyProperties`,
  `vkEnumerateDeviceExtensionProperties` (empty),
  `vkCreateDevice` (one existing queue, no optional features/extensions).
  Physical devices and query values come from the real driver; the reported
  API version is capped at 1.0.
- Device: `vkGetDeviceProcAddr`, `vkDestroyDevice`, `vkCreateBuffer`,
  `vkGetBufferMemoryRequirements`, `vkDestroyBuffer`. Only ordinary
  exclusive-sharing core Vulkan 1.0 buffers are supported, with no sparse
  memory, allocator callback or extension chain.

Unsupported procedure names resolve to NULL. The bridge still cannot run a
Vulkan 1.0-conformant application. The third stage implements bounded buffer
allocation, mapping, queue/pool/command lifetimes, and synchronous fill/copy
submission. The fourth stage adds restricted images, image views, shaders
and graphics pipelines for an offscreen triangle. Arbitrary shader programs,
descriptor objects, general synchronization, Android native buffers,
surface/swapchain/presentation, Vulkan extensions and HAL negotiation
remain unimplemented.

## ANGLE generation path

The second stage is described in [Generated GLES bridge](generated-gles-bridge.md).
The same ELF writer and build target now emit the IA-32 and AArch64 GLES
core libraries from the shared symbol inventory. At that second-stage commit the Vulkan ELF was unchanged
byte-for-byte. Platform-specific EGL/Wayland/GBM/gralloc adapters remain
separate, opt-in guest builds; the existing graphics paths are preserved.

The Vulkan device now owns a single lifetime gate shared by open, synchronous
ioctl dispatch, release and disposal. The gate protects the session set, owner
binding, token counter, live-instance count, all instance/device/resource tables,
and native driver calls. Disposal marks the device closed under the gate,
removes each session, destroys descendants before instances, and unloads the
host library only after those calls return. Later release is idempotent and
ioctl on an already removed session returns ENODEV. The normal synchronous
syscall owner already serializes guest ioctls; this also protects the library
from host teardown/release interleavings. No new Vulkan API was added in
that second stage.

To exercise four actual guest threads, use an SMP-enabled build with the
same Bionic probe:

```sh
dotnet build Podish.Cli -c Release -p:FiberAArch64Smp=true
PODISH_VK_SMP=1 tests/vulkan/run-direct-bridge.sh \
    "$PWD/Podish.Cli/bin/aarch64-smp/Release/net12.0/Podish.Cli.dll" \
    /path/to/android13-rootfs /path/to/host/vulkan/library /path/to/Vulkan-Headers/include
```

A four-vCPU macOS MoltenVK run completed 32 concurrent independent instance
lifetimes and 32 buffer lifetimes on one shared logical device. It also closed
a descriptor with an instance/device/buffer still live, checked stale-token
rejection, then created/destroyed a replacement instance. The process exited
zero. Forced host-side disposal during a blocked driver call was not timed
or stress-injected; the lifetime gate is held across the native call.

## Tests and acceptance

Structural tests and ANGLE ABI regression:

```sh
python3 -m unittest discover -s graphics/bridge -p 'test_*.py' -v
python3 graphics/generate.py --check
python3 android/angle-webgpu/gles-exports.py \
    graphics/guest/include/GLES3/gl3.h /tmp/gles-commands.mjs
node graphics/bridge/test_angle_manifest.mjs /tmp/gles-commands.mjs
python3 graphics/bridge/generate.py /tmp/libvulkan-podish.so
llvm-readelf -h -l -d -s /tmp/libvulkan-podish.so
```

For a real Android linker and host-driver call (test-only Clang+LLD and
Vulkan public headers needed; the bridge build itself does not need them):

```sh
tests/vulkan/run-direct-bridge.sh \
    "$PWD/Podish.Cli/bin/Release/net12.0/Podish.Cli.dll" \
    /path/to/extracted-android13-rootfs /path/to/host/vulkan/library \
    /path/to/Vulkan-Headers/include
```

The script copies only the Bionic loader and runtime libraries into a
temporary guest rootfs. Its probe uses the ordinary AAPCS64 Vulkan
declarations (with compile-time struct layout checks), explicitly dlopens
the embedded bridge, verifies global/instance/device proc scope, and
creates real instance, logical device and buffer objects. It checks
invalid create input, allocator and pNext rejection, queue family bounds,
zero buffer size, wrong-kind tokens, cross-device token isolation,
capacity/INCOMPLETE handling, stale tokens and cleanup.

### 2026-12-05 first-stage acceptance on Apple M5 Max

Base: `9bbf9dc0`. The root worktree's in-progress graphics/input changes
were not applied. The native and browser builds reused the corresponding
already-built baseline fibercpu libraries (managed code rebuilt in the
independent worktree with `FiberishSkipNativeBuild=true`); these results
are not a clean native-emulator recompilation test.

| Test | Result |
|---|---|
| Python structural tests | 2/2 passed |
| ELF repeat generation, PATH limited to Python; also MSBuild generation target with only Python + sh on PATH | Binary and generated C# identical; target exited 0 |
| ELF inspection | ELF64 AArch64 ET_DYN, 18 exported functions, 16 KiB RX/RW PT_LOAD, SysV hash, no relocations or dependencies |
| Native CLI Release managed build | Passed, 0 errors |
| Android 13 Bionic linker + host MoltenVK | Passed, actual Apple M5 Max |
| Android 13 Bionic linker + packaged KosmicKrisp ICD | Passed, actual Apple M5 Max |
| Native IA-32 ANGLE ES3 | Existing ES3 guest regression passed with direct Vulkan enabled, VS Code Electron Metal ANGLE; C guest fixtures built for glibc 2.34 due to available rootfs |
| Browser AArch64 WebAssembly Debug build (1.5m preset) | Passed through CoreCLR Wasm link; no direct host driver or embedded Vulkan resource |
| Native and browser GLES code/manifest | Existing native generation check clean; WebGPU JS + native host exports byte-identical before/after refactoring |
| Browser GLES generated table dispatch | Mock ANGLE scalar/float and staged pointer regression passed |

Representative output:

```text
SHA256 3d3e19ab1969b9c59aa31e9d3562a3e3533537238a76c069078bd0743ae5c14c
Apple M5 Max
PASS: generated Vulkan instance/device/buffer bridge
Apple M5 Max
PASS: generated Vulkan instance/device/buffer bridge
GLES 3.0 probe passed
PASS: Wasm ANGLE generated manifest scalar/float and staged pointer dispatch
```

Both Bionic runs used the real Android 13 loader and host GPU driver, but
not a full Android boot or the standard Android Vulkan HAL. No frame,
GPU submission, Vulkan performance or full browser WebGPU rendering
acceptance is claimed by these results.
