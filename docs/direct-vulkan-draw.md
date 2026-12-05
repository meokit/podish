# Native Vulkan offscreen graphics (experimental)

This fourth stage builds on the [headless transfer slice](direct-vulkan-data-plane.md).
It remains opt-in and does not implement an Android loader, HAL or WSI.

## Image/clear/readback slice

The original 64-byte ioctl ABI remains unchanged for signatures with up to
six arguments. The same table-driven generator adds a 96-byte request
`0xc0605056` for up to ten arguments: words 0–7 are unchanged, words 8–11
hold arguments 7–10 (two register arguments and two AAPCS64 stack arguments).
The generated host table rejects the wrong frame size for an opcode. The
ordinary Vulkan API functions remain thin ELF thunks.

The supported image is 2D, optimal-tiled R8G8B8A8_UNORM, one mip/layer/sample,
exclusive sharing, at most 1024×1024, with transfer source/destination and/or
color attachment usage. Format and image format query results are restricted
to this subset and checked against the actual driver. Memory requirements
are obtained from the driver; bind uses one exclusive, unmappable allocation
at offset zero. An allocation used by an image cannot subsequently be mapped
or bound to a buffer. Outstanding bindings prevent explicit free. This
avoids buffer-image alias/granularity concerns and never exposes native image
storage pages as guest addresses.

The barrier path accepts a single whole-image color barrier, no other barrier
arrays, no ownership transfer and precisely checked stage/access pairs for
UNDEFINED, TRANSFER_DST_OPTIMAL, TRANSFER_SRC_OPTIMAL and
COLOR_ATTACHMENT_OPTIMAL. Each recording tracks initial and resulting image
layout and whether contents have been defined; submit rechecks current state
and ownership before executing, and commits layout after successful native
queue completion. Undefined contents cannot be copied back. Clear accepts
finite normalized RGBA values, and image-to-buffer copy accepts one whole
image, tightly packed, bounded to a validated transfer-destination buffer.
Existing coherent/noncoherent staging rules apply to readback. Resource
release invalidates recorded commands; close drops pools before images and
memory. Image and command counts are bounded.

### Acceptance: 2026-12-05

On Apple M5 Max, Android 13 Bionic explicitly loaded the compiler-free ELF
and exercised both MoltenVK and packaged KosmicKrisp. The probe created and
bound an optimal image, performed native clear and two layout transitions,
copied the image to a mapped buffer, and verified all 1024 RGBA pixels. It
also copied the same image in a separate submit, rejected unsupported format,
illegal create/memory binding and barrier parameters, and checked stale
commands and lifetime cleanup. Four-vCPU / four-thread runs passed with a
live image/pool/mapping abandoned on descriptor close. Existing transfer
probe and owner gate run alongside the image probe.

```sh
PODISH_VK_IMAGE=1 tests/vulkan/run-direct-bridge.sh \
  /path/to/Podish.Cli.dll /path/to/android13-rootfs /path/to/host/vulkan/library /path/to/Vulkan-Headers/include
```

Use `PODISH_VK_SMP=1` with an SMP-enabled CLI. Native code is rebuilt against
existing baseline emulator artifacts (`FiberishSkipNativeBuild=true`).
