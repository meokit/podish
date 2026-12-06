# Android PGR1: one shared linear GPU backing ABI

Current transport is backend-neutral. The Android gralloc HAL allocates
shared pages from `/dev/podish-gpu`; it neither loads libvulkan nor creates
a Vulkan instance/device/image to discover a layout. Host GL and Direct
Vulkan consume the same PGR1 format. This changes the old driver-derived
pitch contract: **rebuild the gralloc HAL and reallocate all old PGR1
handles** when updating. No compatibility layout is maintained.

## Wire contract

Android `native_handle_t` is 48 bytes, header version 12, one fd and
eight 32-bit integers. The fd and metadata are in `data[0..8]`:

| index | field | contract |
|---:|---|---|
| 0 | fd | Emulator-owned typed shared backing PRIME fd |
| 1 | magic | 0x50475231 (PGR1) |
| 2,3 | width,height | each 1..4096; size cap below also applies |
| 4 | format | RGBA8888=1, RGBX8888=2, BGRA8888=5 |
| 5 | pixel stride | byte pitch / 4 |
| 6 | byte pitch | align_up(width × 4, **256**) |
| 7 | offset | **0** |
| 8 | allocation size | align_up(pitch × height, allocator host page alignment), ≤32 MiB |

All values are exact, not lower bounds. Implementation-defined format
(0x22) is normalized to RGBA8888 (1) when allocating, never stored as
an ambiguous transport format. RGBX's unused alpha is ignored by its
consumer; allocation does not imply an API has implemented all color
rendering formats. RGBA, RGBX and BGRA have exactly the same pitch/size
rule and distinct channel interpretation. Protected, CPU-write and
other pixel formats are not offered. The Android mapper locks only
for CPU reads, maps PROT_READ, and retains existing fence/Android caller
responsibilities. This is not a new CPU-pixel producer or fallback.

Allocator ioctl 0x8004b800 reports ABI version 1; 0x8004b802 reports the
native host allocation alignment (16 KiB on the actual M5 Max). Allocate
0xc010b801 consumes page-aligned size, flags=0 and fd=-1; backing owns
32 MiB per allocation, 128 buffers/256 MiB total container-local quota.
Guest page size is **not** assumed to equal host page size. Dimensions,
overflow, exact stat size, format, offset, stride and page-aligned size
are checked when the gralloc HAL validates a transported handle.
HWC selects the GPU-only path from the gralloc profile (`podish`), not
from the Vulkan property, and never uses a CPU fallback for PGR1. Existing
software and WebGPU paths do not use the new PGR1 layout.

Actual Apple M5 Max Metal `minimumLinearTextureAlignmentForPixelFormat`
and `minimumTextureBufferAlignmentForPixelFormat` for RGBA8/BGRA8 both
report 16 bytes. KosmicKrisp reports optimal buffer copy offset/pitch
alignment 1 byte. The fixed 256-byte row rule is independent of these
driver properties (multiple of these actual requirements). The Host GL
implementation independently verified native ANGLE/Metal and
Zink/KosmicKrisp GPU copies including padding with the same rule on
97×63 (512B pitch), 250×65 (1024B), 1×1 (256B), 1023×37 (4096B) and actual
16 KiB external host alignment. A different backend must independently
verify its actual import and copy constraints, not negotiate another PGR1
layout or claim unsupported formats.

## Shared host interface

`Podish.Core/Graphics/Pgr1Layout.cs` (`Podish.Core.Graphics`):

```cs
internal readonly record struct Pgr1Metadata(int Fd, uint Width, uint Height,
    uint Format, uint PixelStride, uint Pitch, uint Offset, uint Size);
internal static bool Pgr1Layout.TryParse(ReadOnlySpan<byte> handle, out Pgr1Metadata metadata);
internal static bool Pgr1Layout.TryParse(ReadOnlySpan<byte> handle, uint hostAlignment, out Pgr1Metadata metadata);
internal static uint Pgr1Layout.NormalizeFormat(uint format);
internal static bool Pgr1Layout.TryCalculate(uint width, uint height, uint hostAlignment,
    out uint pitch, out uint size);
internal static SharedGpuPrimeLease? Pgr1Layout.AcquireDirect(FiberTask task,
    in Pgr1Metadata metadata, ulong nativeAlignment);
```

The backend snapshots exactly `Pgr1Layout.NativeHandleSize` bytes through
its own authoritative guest MMU, calls TryParse (default actual host
page or explicit alignment for deterministic tests), and separately
checks its supported extent/format/resource usage. AcquireDirect
rechecks canonical fields, pins the exact fd from the owning guest
task, and obtains an **exclusive producer import lease only over the
typed emulator-owned backing and exact allocation size**. Backend-specific
native import alignment comes from the host API, not the guest. No
host pointer, arbitrary native fd or function address is accepted from
guest. Existing `SharedGpuPrimeLease`, `SharedGpuEpochs`, explicit
sync-file and Wayland consumer retirement contracts remain authoritative.

## Direct Vulkan native buffer import

Runtime availability now requires actual `VK_EXT_external_memory_host`,
actual external **buffer** import capability for HOST_MAPPED_FOREIGN and
transfer src/dst (not dedicated-only), and native host pointer alignment
compatible with the allocator. The backend validates the native buffer
requirements, actual memory type bit intersection, host-visible/coherent
type, exact allocation size and budget. It creates a private HOST_MAPPED_FOREIGN
VkBuffer alias of the retained backing and a separate privately allocated
**optimal VkImage** for every imported image. Native linear VkImage
layout, rowPitch, external image format support and image memory import
are not part of this design. Guest Vulkan's restricted RGBA8 image domain
continues to accept RGBA/RGBX PGR1 up to 1024×1024 and ordinary validated
color/transfer usage. BGRA PGR1 is available to gralloc/GL, but Vulkan
does not advertise BGRA rendering until its image/pipeline profile actually
supports it. Native-buffer images require optimal tiling.

Release uses a real same-native-queue `vkCmdCopyImageToBuffer` with
`bufferRowLength=pitch/4` and the exact extent, native transfer→host
dependency, and image layout restoration. The backing producer publishes
only after native queue completion, with a ready virtual sync-file.
On same-import reacquire the retained optimal image already holds the
old published frame because native producer import is exclusive. No
redundant reverse copy is required. On first acquisition of an already
published backing after a previous producer/import ended, the write
reservation captures `PriorPublished`, waits for actual retired readers,
then executes genuine `vkCmdCopyBufferToImage` to preserve the old image
before making acquire sem/fence ready. Native image PRESENT is represented
by a private color/transfer layout, never native WSI. Guest may discard
the contents with an ordinary UNDEFINED transition. No CPU pixel relay,
cross-device VkImage handle or unchecked memory alias.

The existing async acquire first waits for any genuine guest release fence,
then reserves the write epoch and waits for actual GPU consumer retirement.
The owner gate is not held across those waits. Submit revalidates the
current acquisition epoch; no old recorded command can write after release.
Failure/cancel/destruction clears reservations correctly; native imports
and backing are destroyed only after completed GPU retirement. An active
canceled write invalidates publication; a cancellation before begin
preserves the prior published epoch. Host GL must adopt the same epoch
contracts; no new backend-specific producer or consumer rules.

## Tests and reproduction

```sh
android/build-gralloc-hal.sh "$ndk" "$mesa" "$output"
# Bionic fixture intentionally contains no libvulkan or Vulkan guest device.
tests/vulkan/run-android-gralloc-neutral.sh "$cli" "$android" \
  "$output/gralloc.podish.so" "$mesa/include/android_stub"
PODISH_VK_NATIVE_BUFFER=1 tests/vulkan/run-direct-bridge.sh "$cli" "$android" "$driver" "$headers"
```

Actual test evidence:
- Gralloc ELF DT_NEEDED only libc and libdl. Real Bionic no-Vulkan probe
  with `PODISH_SHARED_GPU=1` passes RGBA/RGBX/BGRA/implementation-defined
  odd sizes, exact pitch/content size, CPU read-only lock and invalid format,
  unknown metadata, CPU write and quota/side rejection.
- Native direct probe real 37×29 GPU optimal→PGR1 buffer release, two
  acquisitions, 1073 red then 1073 green pixels; destroys/reimports the
  published PGR1 and performs actual GPU buffer→optimal→buffer roundtrip,
  preserving all 1073 green pixels. Actual native semaphore/fence and
  pending acquire cancel/late signal tested. SMP four concurrent imports
  and abandoned owner cleanup pass.
- Stock Android loader with actual new gralloc module and independent
  backing, explicit sync2 PRESENT and QueueSubmit2, 1024 magenta pixels,
  native triangle 288 red/736 blue and three real Wayland GPU frames with
  consumer retirement/reacquire pass. Existing ordinary legacy submit
  and presentation also pass.
- Real Android 13 boot-service graph via `run-android-direct-boot.sh`
  (`allocator` mode): actual Android init, hwservicemanager and registered
  HIDL allocator/mapper, `AHardwareBuffer_allocate=0`, stride 64 pixels
  (256 bytes), native import CPU-write/mismatched usage rejection, native
  GPU draw→release-copy→actual mapper readback 288 red/736 blue,
  `probe.exit=0`. This is not a claim that SurfaceFlinger or the full
  Android desktop is running.
- Shared host metadata/epoch deterministic tests, Native/SMP, Wayland,
  promoted Vulkan copy2/maintenance3/sync2 and old paths are independent
  regressions. See the relevant milestone logs and
  [Direct Vulkan 1.4 roadmap](direct-vulkan-14-roadmap.md).
