# Proposed Android Vulkan HAL veneer (design only)

> Historical milestone record. Previous transport/fallback comparisons are
> evidence from that stage, not current options. Current configuration and
> removal status: [host Vulkan and compositor](host-vulkan-apple.md) and
> [Android WSI](direct-vulkan-android-wsi.md).

The current [direct Vulkan bridge](direct-vulkan-draw.md) is an explicit
Bionic `dlopen` experiment. The stock Android 13 loader cannot use it merely
by renaming its ELF. An incremental HAL design can keep all substantial
state/translation in C# while retaining a very small generated guest ABI.
The subsequent [stage 5 HAL implementation and acceptance](direct-vulkan-hal.md)
records the realized module/wrapper path and the stock loader device-table
blocker. This document preserves the original design proposal; no stub
shortcut is used.

## Evidence from the Android 13 loader and guest Mesa

The actual `libvulkan.so` contains dispatchable-object magic, HAL ID/open,
missing core function and ANDROID_native_buffer diagnostics. The Android
Mesa 26.2.7 `src/vulkan/runtime/vk_android.c` exports `HMI` as a
248-byte `hwvulkan_module_t` on AArch64, opens a `hwvulkan_device_t` with
EnumerateInstanceExtensionProperties/CreateInstance/GetInstanceProcAddr,
and uses `VK_LOADER_DATA` at the start of each dispatchable Vulkan object
(`src/vulkan/runtime/vk_object.h`/`.c`). The initial ICD magic is
`0x01CDC0DE`, subsequently owned/overwritten by the loader. The exact
loader/guest binary observations and missing API list are in the draw doc.

## Generated ELF and minimal veneer

- Add a separate, opt-in AArch64 HAL personality to the existing table-driven
  generator. Keep the old token-based ELF and Venus paths unchanged. Emit
  the `HMI` data symbol (STT_OBJECT), module/method record, name/id strings,
  and guest `open`/`close` veneers. Pin `hardware.h`/`hwvulkan.h` LP64 layout to
  Android 13 with a test-only C layout fixture. Use either narrowly scoped
  ELF `R_AARCH64_RELATIVE` relocations for static guest data pointers or a
  generated ELF initializer to populate those addresses before loader dlsym;
  prefer standard relative relocations if verified by Bionic. No external
  guest linker is necessary. Do not put native host addresses in the HAL.
- `HMI.methods.open` verifies the guest module/id ABI, opens a CLOEXEC
  guest device descriptor, and sends a fixed request. C# allocates and
  initializes the guest-owned `hwvulkan_device_t` record. The short veneer
  fills its guest function-pointer fields using local ELF addresses
  (ADR or relocated data), returns the guest address, and implements close
  through a matching operation/descriptor release. Calling these pointers
  is exclusively guest execution. C# never calls a guest-supplied address.
  Keep the HAL-open session separate from instance-specific descriptors, so
  each instance can use the existing lifetime model and multiple instances
  can coexist. Alternative: C# writes fixed layout fields via CopyToUser and the veneer
  writes only guest module/function pointers. Avoid a static mutable shared
  HAL device object because multiple opens/lifetimes must be independent.
- Use the shared signature inventory to emit distinct HAL-mode veneers for
  Vulkan calls. They look up the descriptor at a fixed offset of a
  dispatchable wrapper, send the **wrapper guest address** as the handle
  argument, and perform the existing synchronous ioctl. No guest-side
  object registry/parameter translation or native driver code. Proc
  resolvers return guest ELF entry addresses only; normal Vulkan APIs may
  still use a separate global temporary descriptor for discovery.

## Dispatchable wrappers from C#

Yes, C# can allocate *guest-owned* wrappers using the emulator VMA/guest
copy interface, with no guest allocator or heavy shim required. A per-owner
anonymous, private, DONTFORK arena (small bounded pages, allocation slots,
no per-object page import) is preferable to one mmap per Vulkan object.
A wrapper for `VkInstance`, `VkPhysicalDevice`, `VkDevice`, `VkQueue` or
`VkCommandBuffer` contains:

| Offset (proposed LP64) | Guest contents |
| --- | --- |
| 0 | `VK_LOADER_DATA`: initial `HWVULKAN_DISPATCH_MAGIC`, then loader-owned dispatch pointer |
| 8 | Bridge opaque token / diagnostic identity (may be guest-writable) |
| 16 | Guest fd for generated ioctl veneer (may be guest-writable) |

C# writes the initial magic, token and fd with CopyToUser, keeping an
**authoritative** map `(owner process, session, wrapper guest address,
kind) -> typed token` and the corresponding native object. The guest
first word may legitimately change; never trust it as a host pointer.
Nor trust the guest-writable token/fd as authorization: the fd only
selects a guest file description, whose session must independently own
the exact wrapper address/kind and current VMA identity. AAPCS64 veneer
loads can fault in guest execution for bad pointers; host validation
still gates every ioctl. Non-dispatchable handles remain typed tokens.
Nested handles/arrays (`VkSubmitInfo.pCommandBuffers`, enumeration, frees,
etc.) are copied and resolved through the same owner map on C# host.

Allocate guest slots only on successful native creation, preflight output
and rollback native objects/slots on write failure. Stable enumeration and
queue handles reuse their wrapper. Use never-reused slot addresses within
a session or generation/quarantine until teardown to avoid stale wrapper
aliasing. Invalidate descendants before freeing slots, with arena identity
and safe DONTFORK/exec teardown, CLOEXEC descriptors and the established
SMP lifetime gate. On a process fork, inherited fd ownership stays with
the parent and wrappers aren't inherited. Never import native driver pages
or expose native function pointers. Wrapper memory is only guest memory.

## Acceptance sequence (no stub shortcut)

1. Generate ABI fixture for `HMI` data and device open/close, loader magic,
   guest function table, Bionic dynamic relocations and real HAL library
   namespace/property selection. Explicit guest loader probe must show
   actual module open and close; don't claim Vulkan on that alone.
2. Implement real instance/physical/device/queue/command wrapper translation,
   owner/rollback tests and standard loader discovery. The Android loader
   checks the mandatory core dispatch table; add required operations with
   complete supported semantics and correct advertised features/extensions,
   not names that silently do nothing. A successful direct `dlopen` probe
   or HMI shape check is not standard loader compatibility. Test the actual
   `libvulkan.so` calls and a genuine offscreen workload through that loader.
3. Broaden validated shader/pipeline/resource/synchronization functionality
   before presentation. Implement real Android native buffer / gralloc /
   sync-FD hooks with typed ownership, then surface/swapchain and HWC.
   Existing Venus default selection and fallback must remain until parity.

This is the historical design proposal, not a compatibility commitment. See
[stage 5 implementation](direct-vulkan-hal.md) for the implemented subset.
