# Maintenance and dynamic rendering promotion gates

The guest still advertises a restricted Vulkan 1.0 profile. Native
KosmicKrisp reports instance 1.3.354 and physical 1.4.354; its advertised
extensions and optional features are not automatically guest features.

## Maintenance1

The fixed registry identifies `VK_KHR_maintenance1` v2, one command
`vkTrimCommandPoolKHR`, no external dependency and promotion to core 1.1.
Native core 1.1 or actual KHR advertisement is required; additionally no
exposed transfer-only queue family is allowed until that family can record
the supported transfer commands. The current KosmicKrisp queue is graphics,
compute, transfer. Native trim entrypoint is required at device creation;
the generated KHR alias is resolved only with the guest extension enabled.
Trim passes the exact owned native pool and flags zero, and does not clear
command recordings or pending references. The native call can release unused
pool memory while admitted command buffers remain valid.

Finite in-bounds integer negative-height viewports are accepted only when
maintenance1 is enabled. Bounds use min/max of the two Y endpoints, including
static full-target viewport compatibility and dynamic bounds. The native
driver receives the actual negative height. Depth range remains [0, 1].
Format feature transfer bits are exposed only for the implemented format
domain and actual native capability. RGBA8 linear/optimal transfer SRC/DST
queries reflect native bits, depth is destination-only. Pool capacity/maxSets
exhaustion returns VK_ERROR_OUT_OF_POOL_MEMORY when maintenance1 is enabled;
global emulator quota stays OUT_OF_DEVICE_MEMORY.

The restricted profile does not claim support for 3D-to-2D-array compatible
images, block compressed formats, arbitrary mip/layer/format combinations
or transfer-only native queues. No version bump.

Actual Bionic token, direct HAL SMP four instances, stock Android loader:
native static and dynamic negative viewport invert the asymmetric SPIR-V
triangle, each retaining 288 red and 736 blue pixels with red distribution
in the opposite half; original positive viewport still passes. Descriptor
pool exhaustion returns OUT_OF_POOL_MEMORY. Real trim is exercised while
future transfer commands are admitted, then actual copy/blit/resolve and
readback complete. Core/extension resolver disabled when not enabled.
