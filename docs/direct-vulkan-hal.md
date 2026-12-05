# Generated Android HAL experiment

The existing ordinary Vulkan token bridge and Venus default remain unchanged.
This is an opt-in HAL personality following [the HAL design](direct-vulkan-hal-design.md).

## Module ABI and open/close (stage 5A)

Native AArch64 builds generate and embed `vulkan.podish-direct.so` using the
same Python-only generator/MSBuild target as the existing bridges. Set
`PODISH_DIRECT_VULKAN_LIBRARY` to a trusted native Vulkan driver and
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
Scope-specific global discovery uses a temporary descriptor; until the
wrapper implementation, other Vulkan calls fail closed, not token handles
masquerading as dispatch pointers.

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
